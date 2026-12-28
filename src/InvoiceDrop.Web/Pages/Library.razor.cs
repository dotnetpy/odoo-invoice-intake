using System.Collections.Immutable;
using InvoiceDrop.Core.Library;
using InvoiceDrop.Core.Processing;
using InvoiceDrop.Web.Components;
using InvoiceDrop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.FluentUI.AspNetCore.Components;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;

namespace InvoiceDrop.Web.Pages;

/// <summary>The shared library: folders, recent, review, recycle and search, with the command bar.</summary>
public sealed partial class Library
{
    private static readonly TimeSpan ActivePoll = TimeSpan.FromSeconds(4);
    private const string RootKey = "root";
    private static readonly TimeSpan IdlePoll = TimeSpan.FromSeconds(30);

    private readonly Selection _selection = new();
    private readonly CancellationTokenSource _stopping = new();
    private List<Row> _rows = [];
    private ImmutableArray<InvoiceSummary> _invoices = [];
    private LibraryView _view;
    private ReportFilter? _report;
    private string? _loadedKey;
    private bool _loading;
    private bool _tiles;
    private bool _showDetails;
    private SortKey _sort = SortKey.Modified;
    private bool _descending = true;
    private StatusFilter _filter;
    private InvoiceDetail? _detail;
    private bool _detailLoading;
    private string? _detailFor;
    private (IReadOnlyList<MenuEntry> Entries, string Label, double X, double Y)? _menu;
    private string? _focusAfterMenu;
    private DialogKind _dialog;
    private string _dialogText = "";
    private string? _dialogError;
    private string? _moveTarget;
    private bool _busy;
    private string? _notice;
    private bool _noticeError;
    private string? _liveText;
    private HashSet<string>? _dragKeys;
    private string? _dropKey;
    private ElementReference _fileInput;
    private ElementReference _cameraInput;
    private bool _inputsWatched;
    private string? _focusPending;
    private Timer? _poll;

    private enum SortKey
    {
        Name,
        Modified,
        Supplier,
        Total,
        Status,
    }

    private enum StatusFilter
    {
        All,
        InProgress,
        Posted,
        Review,
        Duplicate,
    }

    private enum MenuKind
    {
        Sort,
        Filter,
    }

    private enum DialogKind
    {
        None,
        NewFolder,
        Rename,
        Move,
        Discard,
        DeleteFolder,
    }

    [Parameter]
    public string? FolderId { get; set; }

    /// <summary>The search text, from the address.</summary>
    private string? Query { get; set; }

    [Inject]
    private LibraryApi Api { get; set; } = default!;

    [Inject]
    private ApiSettings Settings { get; set; } = default!;

    [Inject]
    private LibraryState State { get; set; } = default!;

    [Inject]
    private LibraryScript Script { get; set; } = default!;

    [Inject]
    private UploadManager Uploads { get; set; } = default!;

    [Inject]
    private NavigationManager Nav { get; set; } = default!;

    [Inject]
    private OriginalFiles Files { get; set; } = default!;

    private string Title => _view switch
    {
        LibraryView.Recent => "Recentes",
        LibraryView.Review => "Por rever",
        LibraryView.Recycle => "Reciclagem",
        LibraryView.Search => $"Resultados para «{Query}»",
        LibraryView.Report => _report is { } report ? ReportLinks.Title(report) : "Relatório",
        _ => State.Folder(FolderId)?.Name ?? "Os meus ficheiros",
    };

    private string EmptyText => _view switch
    {
        LibraryView.Recent => "Ainda não há faturas.",
        LibraryView.Review => "Nada por rever.",
        LibraryView.Recycle => "A reciclagem está vazia.",
        LibraryView.Search => "Nenhuma fatura corresponde à pesquisa.",
        LibraryView.Report when _report is null => "O endereço do relatório não é válido. Abra-o de novo a partir do Dashboard.",
        LibraryView.Report => "Nenhuma fatura neste grupo e período.",
        _ when _filter != StatusFilter.All => "Nenhuma fatura com este filtro.",
        _ => "Esta pasta está vazia. Arraste faturas para aqui ou use Carregar.",
    };

    private Icon EmptyIcon => _view switch
    {
        LibraryView.Review => new Icons.Regular.Size48.CheckmarkCircle(),
        LibraryView.Recycle => new Icons.Regular.Size48.Delete(),
        LibraryView.Search => new Icons.Regular.Size48.Search(),
        _ => new Icons.Regular.Size48.Folder(),
    };

    private List<Row> SelectedRows => [.. _rows.Where(r => _selection.Contains(r.Key))];

    private List<InvoiceSummary> SelectedInvoices => [.. SelectedRows.Select(r => r.Invoice).OfType<InvoiceSummary>()];

    private InvoiceSummary? SingleInvoice => _selection.Count == 1 ? SelectedRows.FirstOrDefault()?.Invoice : null;

    private FolderInfo? SingleFolder => _selection.Count == 1 ? SelectedRows.FirstOrDefault()?.Folder : null;

    /// <summary>The commands for the current selection, as the command bar and the context menu show them.</summary>
    private List<MenuEntry> Commands
    {
        get
        {
            var list = new List<MenuEntry>();
            var selected = SelectedRows;
            if (selected.Count == 0)
            {
                if (_view == LibraryView.Folder)
                {
                    list.Add(new("Pasta nova", new Icons.Regular.Size20.FolderAdd(), StartNewFolder));
                }

                if (_view is not (LibraryView.Recycle or LibraryView.Report))
                {
                    list.Add(new("Carregar", new Icons.Regular.Size20.ArrowUpload(), PickFilesAsync));
                    list.Add(new("Fotografar", new Icons.Regular.Size20.Camera(), TakePhotoAsync));
                }

                list.Add(new("Atualizar", new Icons.Regular.Size20.ArrowClockwise(), () => LoadAsync(force: true)));
                return list;
            }

            var invoicesSelected = selected.Select(r => r.Invoice).OfType<InvoiceSummary>().ToList();
            var single = selected.Count == 1 ? selected[0] : null;
            if (_view == LibraryView.Recycle)
            {
                list.Add(new("Restaurar", new Icons.Regular.Size20.ArrowUndo(), () => BatchAsync("restore")));
                return list;
            }

            if (single is not null)
            {
                list.Add(new("Abrir", new Icons.Regular.Size20.Open(), () => OpenAsync(single)));
                if (single.Invoice is { CanReview: true } toReview)
                {
                    list.Add(new("Rever", new Icons.Regular.Size20.Edit(), () => ReviewAsync(toReview)));
                }

                if (single.Invoice is { HasOriginal: true } invoice)
                {
                    list.Add(new("Transferir", new Icons.Regular.Size20.ArrowDownload(), () => Files.SaveAsync(invoice)));
                }

                list.Add(new("Mudar o nome", new Icons.Regular.Size20.Rename(), StartRename));
            }

            list.Add(new("Mover para", new Icons.Regular.Size20.FolderArrowRight(), StartMove));
            if (invoicesSelected.Count > 0 && invoicesSelected.Any(i => i.Status is InvoiceStatus.NeedsReview or InvoiceStatus.Duplicate))
            {
                list.Add(new("Reprocessar", new Icons.Regular.Size20.ArrowSync(), () => BatchAsync("reprocess")));
            }

            if (invoicesSelected.Count == selected.Count && invoicesSelected.All(i => i.Status != InvoiceStatus.Processing))
            {
                list.Add(new("Descartar", new Icons.Regular.Size20.Delete(), StartDiscard) { Danger = true });
            }

            // Deleting folders is for admins; the API checks it too.
            if (single?.Folder is not null && State.Caller is { IsAdmin: true })
            {
                list.Add(new("Eliminar", new Icons.Regular.Size20.Delete(), StartDeleteFolder) { Danger = true });
            }

            return list;
        }
    }

    protected override void OnInitialized()
    {
        State.Changed += OnStateChanged;
        Uploads.Uploaded += OnUploaded;
        Nav.LocationChanged += OnLocationChanged;
        _poll = new Timer(_ => _ = InvokeAsync(() => LoadAsync(force: false, quiet: true)));
    }

    protected override Task OnParametersSetAsync() => ApplyLocationAsync();

    /// <summary>
    /// Shows what the address asks for. Called on parameters and on every navigation: going from the
    /// top folder to another view keeps the same parameters, so Blazor does not set them again.
    /// </summary>
    private async Task ApplyLocationAsync()
    {
        var relative = Nav.ToBaseRelativePath(Nav.Uri).Split('#')[0];
        var path = relative.Split('?')[0];
        Query = SearchText(relative);
        _view = path switch
        {
            "recentes" => LibraryView.Recent,
            "por-rever" => LibraryView.Review,
            "reciclagem" => LibraryView.Recycle,
            "pesquisa" => LibraryView.Search,
            ReportLinks.PagePath => LibraryView.Report,
            _ => LibraryView.Folder,
        };
        _report = _view == LibraryView.Report ? ReportLinks.Parse(relative.Contains('?', StringComparison.Ordinal) ? relative[relative.IndexOf('?', StringComparison.Ordinal)..] : null) : null;
        State.CurrentFolderId = _view == LibraryView.Folder ? FolderId : null;
        var key = $"{_view}|{FolderId}|{Query}|{(_report is null ? null : ReportLinks.Query(_report))}";
        if (key != _loadedKey)
        {
            _loadedKey = key;
            _selection.Clear();
            _rows = [];
            _invoices = [];
            _detail = null;
            _menu = null;
            _dialog = DialogKind.None;
            _notice = null;
            await LoadAsync(force: true);
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_inputsWatched)
        {
            _inputsWatched = true;
            await Script.StartAsync();
            await Script.WatchInputAsync(_fileInput);
            await Script.WatchInputAsync(_cameraInput);
        }

        if (_focusPending is { } key)
        {
            _focusPending = null;
            await Script.FocusItemAsync(key);
        }
    }

    private static string? SearchText(string relative)
    {
        var at = relative.IndexOf('?', StringComparison.Ordinal);
        if (at < 0)
        {
            return null;
        }

        foreach (var pair in relative[(at + 1)..].Split('&'))
        {
            if (pair.StartsWith("q=", StringComparison.Ordinal))
            {
                return Uri.UnescapeDataString(pair[2..].Replace('+', ' '));
            }
        }

        return null;
    }

    private static string FolderKey(string id) => $"f:{id}";

    private static string InvoiceKey(string id) => $"i:{id}";

    private async Task LoadAsync(bool force, bool quiet = false)
    {
        if (_view == LibraryView.Search && string.IsNullOrWhiteSpace(Query))
        {
            _rows = [];
            return;
        }

        if (_view == LibraryView.Report && _report is null)
        {
            _rows = [];
            return;
        }

        if (!quiet)
        {
            _loading = true;
        }

        var loaded = await State.RunAsync(async () =>
        {
            _invoices = await Api.ListAsync(_view, _view == LibraryView.Folder ? FolderId : null, Query, _report, _stopping.Token);
            if (force && _view == LibraryView.Folder)
            {
                await State.RefreshFoldersAsync(_stopping.Token);
            }
        });
        _loading = false;
        if (loaded)
        {
            BuildRows();
            await LoadDetailAsync(force: quiet);
        }

        var active = _invoices.Any(i => i.InProgress) || Uploads.ActiveCount > 0;
        _poll?.Change(active ? ActivePoll : IdlePoll, Timeout.InfiniteTimeSpan);
        if (quiet && loaded)
        {
            await State.RefreshCountsAsync(_stopping.Token);
        }

        StateHasChanged();
    }

    private void BuildRows()
    {
        IEnumerable<Row> folders = _view == LibraryView.Folder && _filter == StatusFilter.All
            ? State.Folders.Where(f => f.ParentId == FolderId).OrderBy(f => f.Name, StringComparer.Create(Texts.Culture, true)).Select(f => new Row(FolderKey(f.Id), f, null))
            : [];
        var shown = _invoices.Where(i => _filter switch
        {
            StatusFilter.InProgress => i.InProgress,
            StatusFilter.Posted => i.Status == InvoiceStatus.Posted,
            StatusFilter.Review => i.Status == InvoiceStatus.NeedsReview,
            StatusFilter.Duplicate => i.Status == InvoiceStatus.Duplicate,
            _ => true,
        });
        var comparer = StringComparer.Create(Texts.Culture, true);
        var ordered = _sort switch
        {
            SortKey.Name => shown.OrderBy(i => i.Name, comparer),
            SortKey.Supplier => shown.OrderBy(i => i.SupplierName ?? "", comparer),
            SortKey.Total => shown.OrderBy(i => i.Total ?? 0),
            SortKey.Status => shown.OrderBy(i => Texts.Status(i.Status), comparer),
            _ => shown.OrderBy(i => i.UpdatedAt),
        };
        var invoiceRows = (_descending ? ordered.Reverse() : ordered).Select(i => new Row(InvoiceKey(i.Id), null, i));
        _rows = [.. folders, .. invoiceRows];
        _selection.Reset([.. _rows.Select(r => r.Key)]);
    }

    private async Task LoadDetailAsync(bool force)
    {
        var invoice = SingleInvoice;
        if (!_showDetails || invoice is null)
        {
            _detail = null;
            _detailFor = null;
            return;
        }

        if (!force && _detailFor == invoice.Id && _detail is not null)
        {
            return;
        }

        if (_detailFor != invoice.Id)
        {
            _detail = null;
        }

        _detailFor = invoice.Id;
        _detailLoading = true;
        await State.RunAsync(async () => _detail = await Api.DetailAsync(invoice.Id, _stopping.Token));
        _detailLoading = false;
    }

    private async Task SelectionChangedAsync()
    {
        _liveText = _selection.Count == 0 ? "Nenhum item selecionado." : Texts.Count(_selection.Count, "item selecionado", "itens selecionados");
        await LoadDetailAsync(force: false);
    }

    private async Task Click(Row row, MouseEventArgs e)
    {
        _selection.Click(row.Key, e.ShiftKey, e.MetaKey || e.CtrlKey);
        await SelectionChangedAsync();
    }

    private async Task Toggle(Row row)
    {
        _selection.Click(row.Key, shift: false, toggle: true);
        await SelectionChangedAsync();
    }

    private async Task ClearSelection()
    {
        if (!_selection.IsEmpty)
        {
            _selection.Clear();
            await SelectionChangedAsync();
        }
    }

    private async Task OpenAsync(Row row)
    {
        if (row.Folder is { } folder)
        {
            Nav.NavigateTo($"pasta/{folder.Id}");
            return;
        }

        if (row.Invoice is { CanReview: true } toReview)
        {
            await ReviewAsync(toReview);
            return;
        }

        if (row.Invoice is { } invoice)
        {
            _selection.Click(row.Key, shift: false, toggle: false);
            _showDetails = true;
            await LoadDetailAsync(force: true);
        }
    }

    private Task ReviewAsync(InvoiceSummary invoice)
    {
        Nav.NavigateTo($"rever/{Uri.EscapeDataString(invoice.Id)}");
        return Task.CompletedTask;
    }

    private async Task ToggleDetailsAsync()
    {
        _showDetails = !_showDetails;
        await LoadDetailAsync(force: false);
    }

    private async Task KeyDownAsync(KeyboardEventArgs e)
    {
        var toggle = e.MetaKey || e.CtrlKey;
        switch (e.Key)
        {
            case "ArrowDown":
            case "ArrowRight" when _tiles:
                _selection.Move(1, e.ShiftKey, toggle);
                break;
            case "ArrowUp":
            case "ArrowLeft" when _tiles:
                _selection.Move(-1, e.ShiftKey, toggle);
                break;
            case "Home":
                _selection.Home(e.ShiftKey);
                break;
            case "End":
                _selection.End(e.ShiftKey);
                break;
            case " ":
                _selection.ToggleFocused();
                break;
            case "a" or "A" when toggle:
                _selection.SelectAll();
                break;
            case "Escape":
                _selection.Clear();
                break;
            case "Enter":
                if (_rows.FirstOrDefault(r => r.Key == _selection.Focus) is { } focused)
                {
                    await OpenAsync(focused);
                }

                return;
            case "F2" when _selection.Count == 1 && _view != LibraryView.Recycle:
                await StartRename();
                return;
            case "Delete" or "Backspace" when Commands.Any(c => c.Label == "Descartar"):
                await StartDiscard();
                return;
            case "ContextMenu":
            case "F10" when e.ShiftKey:
                if (_rows.FirstOrDefault(r => r.Key == _selection.Focus) is { } target)
                {
                    _selection.ContextClick(target.Key);
                    _focusAfterMenu = target.Key;
                    _menu = (Commands, "Ações", 240, 200);
                }

                return;
            default:
                return;
        }

        _focusPending = _selection.Focus;
        await SelectionChangedAsync();
    }

    private async Task OpenContextMenu(Row row, MouseEventArgs e)
    {
        _selection.ContextClick(row.Key);
        await SelectionChangedAsync();
        _focusAfterMenu = row.Key;
        _menu = (Commands, "Ações", e.PageX, e.PageY);
    }

    private async Task OpenBackgroundMenu(MouseEventArgs e)
    {
        await ClearSelection();
        _focusAfterMenu = null;
        _menu = (Commands, "Ações", e.PageX, e.PageY);
    }

    private void OpenMenu(MenuKind kind, MouseEventArgs e)
    {
        _focusAfterMenu = null;
        var x = Math.Max(8, e.PageX - 120);
        var y = e.PageY + 16;
        if (kind == MenuKind.Sort)
        {
            MenuEntry Sort(SortKey key, string label) => new(label, new Icons.Regular.Size16.ArrowSort(), () => SetSort(key)) { Checked = _sort == key };
            _menu = ([
                Sort(SortKey.Name, "Nome"),
                Sort(SortKey.Modified, "Modificado"),
                Sort(SortKey.Supplier, "Fornecedor"),
                Sort(SortKey.Total, "Total"),
                Sort(SortKey.Status, "Estado"),
                new("Ascendente", new Icons.Regular.Size16.ArrowUp(), () => SetDirection(false)) { Checked = !_descending },
                new("Descendente", new Icons.Regular.Size16.ArrowDown(), () => SetDirection(true)) { Checked = _descending },
            ], "Ordenar", x, y);
        }
        else
        {
            MenuEntry Filter(StatusFilter value) => new(FilterLabel(value), new Icons.Regular.Size16.Filter(), () => SetFilter(value)) { Checked = _filter == value };
            _menu = ([.. Enum.GetValues<StatusFilter>().Select(Filter)], "Filtrar", x, y);
        }
    }

    private async Task CloseMenuAsync()
    {
        _menu = null;
        if (_focusAfterMenu is not null)
        {
            _focusPending = _focusAfterMenu;
            _focusAfterMenu = null;
        }

        await Task.CompletedTask;
    }

    private static string FilterLabel(StatusFilter value) => value switch
    {
        StatusFilter.InProgress => "Em leitura",
        StatusFilter.Posted => "Lançadas",
        StatusFilter.Review => "Por rever",
        StatusFilter.Duplicate => "Duplicadas",
        _ => "Todas",
    };

    private Task SetSort(SortKey key)
    {
        if (_sort == key)
        {
            _descending = !_descending;
        }
        else
        {
            _sort = key;
            _descending = key == SortKey.Modified;
        }

        BuildRows();
        return Task.CompletedTask;
    }

    private Task SetDirection(bool value)
    {
        _descending = value;
        BuildRows();
        return Task.CompletedTask;
    }

    private Task SetFilter(StatusFilter value)
    {
        _filter = value;
        BuildRows();
        return Task.CompletedTask;
    }

    private RenderFragment Header(SortKey key, string label, string css) => builder =>
    {
        builder.OpenElement(0, "span");
        builder.AddAttribute(1, "role", "columnheader");
        builder.AddAttribute(2, "class", css);
        builder.AddAttribute(3, "aria-sort", _sort != key ? "none" : _descending ? "descending" : "ascending");
        builder.OpenElement(4, "button");
        builder.AddAttribute(5, "type", "button");
        builder.AddAttribute(6, "class", "sort-button");
        builder.AddAttribute(7, "onclick", EventCallback.Factory.Create(this, () => SetSort(key)));
        builder.AddContent(8, label);
        if (_sort == key)
        {
            builder.AddContent(9, _descending ? " ↓" : " ↑");
        }

        builder.CloseElement();
        builder.CloseElement();
    };

    private static Icon RowIcon(Row row) => row switch
    {
        { Folder: not null } => new Icons.Filled.Size24.Folder(),
        { Invoice.MediaType: "application/pdf" } => new Icons.Regular.Size24.DocumentPdf(),
        _ => new Icons.Regular.Size24.Image(),
    };

    private static string RowLabel(Row row) => row.Invoice is { } i
        ? string.Join(", ", new[] { i.Name, Texts.Status(i.Status), i.SupplierName, Texts.Money(i.Total) }.Where(s => !string.IsNullOrEmpty(s)))
        : $"{row.Name}, pasta";

    private async Task PickFilesAsync() => await Script.PickAsync(_fileInput);

    private async Task TakePhotoAsync() => await Script.PickAsync(_cameraInput);

    private Task StartNewFolder()
    {
        OpenDialog(DialogKind.NewFolder, "");
        return Task.CompletedTask;
    }

    private Task StartRename()
    {
        if (SelectedRows is [var row])
        {
            OpenDialog(DialogKind.Rename, row.Name);
        }

        return Task.CompletedTask;
    }

    private Task StartMove()
    {
        _moveTarget = _view == LibraryView.Folder ? FolderId : null;
        OpenDialog(DialogKind.Move, "");
        return Task.CompletedTask;
    }

    private Task StartDiscard()
    {
        OpenDialog(DialogKind.Discard, "");
        return Task.CompletedTask;
    }

    private Task StartDeleteFolder()
    {
        OpenDialog(DialogKind.DeleteFolder, "");
        return Task.CompletedTask;
    }

    private void OpenDialog(DialogKind kind, string text)
    {
        _dialog = kind;
        _dialogText = text;
        _dialogError = null;
        _focusAfterMenu = null;
    }

    private void CloseDialog()
    {
        _dialog = DialogKind.None;
        _dialogError = null;
        _focusPending = _selection.Focus;
    }

    private async Task SubmitNameAsync()
    {
        var name = _dialogText.Trim();
        if (name.Length == 0 || _busy)
        {
            return;
        }

        _busy = true;
        try
        {
            if (_dialog == DialogKind.NewFolder)
            {
                var created = await Api.CreateFolderAsync(name, FolderId, _stopping.Token);
                Say($"Pasta «{created.Name}» criada.");
            }
            else if (SelectedRows is [var row])
            {
                if (row.Folder is { } folder)
                {
                    await Api.UpdateFolderAsync(folder.Id, new FolderRequest(name), _stopping.Token);
                }
                else if (row.Invoice is { } invoice)
                {
                    await Api.RenameAsync(invoice.Id, name, _stopping.Token);
                }

                Say("Nome alterado.");
            }

            _dialog = DialogKind.None;
            await LoadAsync(force: true);
        }
        catch (ApiException error)
        {
            _dialogError = Texts.Error(error.Code);
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>The folders a move can go to, as an indented tree, the top first.</summary>
    private IEnumerable<(FolderInfo? Folder, int Depth)> MoveTargets()
    {
        yield return (null, 0);
        var comparer = StringComparer.Create(Texts.Culture, true);
        var children = State.Folders.ToLookup(f => f.ParentId ?? "");
        var stack = new Stack<(FolderInfo, int)>(children[""].OrderByDescending(f => f.Name, comparer).Select(f => (f, 1)));
        while (stack.Count > 0)
        {
            var (folder, depth) = stack.Pop();
            yield return (folder, depth);
            foreach (var child in children[folder.Id].OrderByDescending(f => f.Name, comparer))
            {
                stack.Push((child, depth + 1));
            }
        }
    }

    /// <summary>Folders a selected folder cannot move into: itself and everything inside it.</summary>
    private HashSet<string> BlockedTargets()
    {
        var blocked = new HashSet<string>(SelectedRows.Select(r => r.Folder?.Id).OfType<string>(), StringComparer.Ordinal);
        bool grew;
        do
        {
            grew = false;
            foreach (var folder in State.Folders)
            {
                if (folder.ParentId is { } parent && blocked.Contains(parent) && blocked.Add(folder.Id))
                {
                    grew = true;
                }
            }
        }
        while (grew);
        return blocked;
    }

    private async Task SubmitMoveAsync()
    {
        _busy = true;
        try
        {
            await MoveAsync(SelectedRows, _moveTarget);
            _dialog = DialogKind.None;
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task MoveAsync(IReadOnlyList<Row> moving, string? target)
    {
        var blocked = BlockedTargets();
        if (target is not null && moving.Any(r => r.Folder is not null) && blocked.Contains(target))
        {
            Say("Não é possível mover uma pasta para dentro dela mesma.", error: true);
            return;
        }

        var failures = 0;
        var moved = 0;
        try
        {
            foreach (var folder in moving.Select(r => r.Folder).OfType<FolderInfo>())
            {
                await Api.UpdateFolderAsync(folder.Id, new FolderRequest(null, target, Move: true), _stopping.Token);
                moved++;
            }

            var ids = moving.Select(r => r.Invoice?.Id).OfType<string>().ToList();
            if (ids.Count > 0)
            {
                var answer = await Api.BatchAsync("move", ids, target, _stopping.Token);
                moved += answer.Results.Count(r => r.Result == LibraryResult.Done);
                failures += answer.Results.Count(r => r.Result != LibraryResult.Done);
            }

            var where = State.Folder(target)?.Name ?? "Os meus ficheiros";
            Say(failures == 0
                ? $"{Texts.Count(moved, "item movido", "itens movidos")} para «{where}»."
                : $"{Texts.Count(moved, "item movido", "itens movidos")}; {Texts.Count(failures, "não pôde", "não puderam")} ser movido(s).", failures > 0);
        }
        catch (ApiException error)
        {
            Say(Texts.Error(error.Code), error: true);
        }

        await LoadAsync(force: true);
    }

    private async Task SubmitDiscardAsync()
    {
        _dialog = DialogKind.None;
        await BatchAsync("discard");
    }

    private async Task SubmitDeleteFolderAsync()
    {
        if (SingleFolder is not { } folder)
        {
            return;
        }

        _busy = true;
        try
        {
            await Api.DeleteFolderAsync(folder.Id, _stopping.Token);
            _dialog = DialogKind.None;
            Say($"Pasta «{folder.Name}» eliminada.");
            await LoadAsync(force: true);
        }
        catch (ApiException error)
        {
            _dialogError = error.Code == "not_allowed" ? "A pasta não está vazia. Mova ou descarte primeiro o que tem dentro." : Texts.Error(error.Code);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task BatchAsync(string action)
    {
        var ids = SelectedInvoices.Select(i => i.Id).ToList();
        if (ids.Count == 0)
        {
            return;
        }

        try
        {
            var answer = await Api.BatchAsync(action, ids, null, _stopping.Token);
            var done = answer.Results.Count(r => r.Result == LibraryResult.Done);
            var refused = answer.Results.Length - done;
            var verb = action switch
            {
                "discard" => ("descartada", "descartadas"),
                "restore" => ("restaurada", "restauradas"),
                _ => ("enviada para nova leitura", "enviadas para nova leitura"),
            };
            var text = Texts.Count(done, $"fatura {verb.Item1}", $"faturas {verb.Item2}") + ".";
            if (action == "discard" && done > 0)
            {
                text += " O Odoo não foi alterado.";
            }

            if (refused > 0)
            {
                text += $" {Texts.Count(refused, "não pôde", "não puderam")} ser alterada(s) no estado atual.";
            }

            Say(text, refused > 0);
        }
        catch (ApiException error)
        {
            Say(Texts.Error(error.Code), error: true);
        }

        _selection.Clear();
        await LoadAsync(force: false);
        await State.RefreshCountsAsync(_stopping.Token);
    }

    private void DragStart(Row row)
    {
        if (!_selection.Contains(row.Key))
        {
            _selection.Click(row.Key, shift: false, toggle: false);
        }

        _dragKeys = [.. _selection.Ids];
    }

    private void DragEnd()
    {
        _dragKeys = null;
        _dropKey = null;
    }

    private void EnterDrop(Row row)
    {
        if (row.Folder is not null && _dragKeys?.Contains(row.Key) != true)
        {
            _dropKey = row.Key;
        }
    }

    private void LeaveDrop(string key)
    {
        if (_dropKey == key)
        {
            _dropKey = null;
        }
    }

    private async Task DropOnRowAsync(Row row)
    {
        if (row.Folder is { } folder)
        {
            await DropAsync(folder.Id);
        }
    }

    /// <summary>Items dragged inside the page; files from the computer are handled by the script.</summary>
    private async Task DropAsync(string? folderId)
    {
        var keys = _dragKeys;
        DragEnd();
        if (keys is null || (folderId is not null && keys.Contains(FolderKey(folderId))))
        {
            return;
        }

        var moving = _rows.Where(r => keys.Contains(r.Key)).ToList();
        if (moving.Count > 0)
        {
            await MoveAsync(moving, folderId);
        }
    }

    private void Say(string text, bool error = false)
    {
        _notice = text;
        _noticeError = error;
        _liveText = text;
    }

    private void OnStateChanged() => _ = InvokeAsync(() =>
    {
        if (_view == LibraryView.Folder)
        {
            BuildRows();
        }

        StateHasChanged();
    });

    private void OnLocationChanged(object? sender, Microsoft.AspNetCore.Components.Routing.LocationChangedEventArgs e) =>
        _ = InvokeAsync(async () =>
        {
            await ApplyLocationAsync();
            StateHasChanged();
        });

    private void OnUploaded(UploadItem item) => _ = InvokeAsync(() => LoadAsync(force: false, quiet: true));

    public async ValueTask DisposeAsync()
    {
        State.Changed -= OnStateChanged;
        Uploads.Uploaded -= OnUploaded;
        Nav.LocationChanged -= OnLocationChanged;
        await _stopping.CancelAsync();
        _stopping.Dispose();
        if (_poll is not null)
        {
            await _poll.DisposeAsync();
        }
    }

    /// <summary>A folder or an invoice in the list.</summary>
    private sealed record Row(string Key, FolderInfo? Folder, InvoiceSummary? Invoice)
    {
        public string Name => Folder?.Name ?? Invoice?.Name ?? "";
    }
}
