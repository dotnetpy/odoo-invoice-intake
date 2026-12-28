namespace OdooInvoiceIntake.Web.Services;

/// <summary>
/// Which items are selected, the way a file explorer does it: a click selects one, Shift extends
/// from the anchor, Cmd or Ctrl toggles. Items are identified by id, in the order shown.
/// </summary>
public sealed class Selection
{
    private readonly HashSet<string> _selected = new(StringComparer.Ordinal);
    private IReadOnlyList<string> _order = [];

    /// <summary>The item Shift extends from.</summary>
    public string? Anchor { get; private set; }

    /// <summary>The item with the keyboard focus.</summary>
    public string? Focus { get; private set; }

    public int Count => _selected.Count;

    public bool IsEmpty => _selected.Count == 0;

    public bool Contains(string id) => _selected.Contains(id);

    /// <summary>The selected ids, in the order shown.</summary>
    public IReadOnlyList<string> Ids => [.. _order.Where(_selected.Contains)];

    /// <summary>Sets the items shown, keeping only the selected ones still there.</summary>
    public void Reset(IReadOnlyList<string> items)
    {
        _order = items;
        _selected.IntersectWith(items);
        if (Anchor is not null && !items.Contains(Anchor))
        {
            Anchor = null;
        }

        if (Focus is not null && !items.Contains(Focus))
        {
            Focus = items.Count > 0 ? items[0] : null;
        }
    }

    public void Click(string id, bool shift, bool toggle)
    {
        if (shift && Anchor is not null)
        {
            if (!toggle)
            {
                _selected.Clear();
            }

            _selected.UnionWith(Range(Anchor, id));
        }
        else if (toggle)
        {
            if (!_selected.Remove(id))
            {
                _selected.Add(id);
            }

            Anchor = id;
        }
        else
        {
            _selected.Clear();
            _selected.Add(id);
            Anchor = id;
        }

        Focus = id;
    }

    /// <summary>Right click: keeps a selection that holds the item, otherwise selects only it.</summary>
    public void ContextClick(string id)
    {
        if (!_selected.Contains(id))
        {
            Click(id, shift: false, toggle: false);
        }

        Focus = id;
    }

    /// <summary>Moves the focus by <paramref name="step"/>; Shift extends, Cmd or Ctrl only moves.</summary>
    public void Move(int step, bool shift, bool toggle)
    {
        var at = Focus is null ? -1 : IndexOf(Focus);
        MoveTo(at < 0 ? (step > 0 ? 0 : _order.Count - 1) : at + step, shift, toggle);
    }

    public void Home(bool shift) => MoveTo(0, shift, toggle: false);

    public void End(bool shift) => MoveTo(_order.Count - 1, shift, toggle: false);

    private void MoveTo(int index, bool shift, bool toggle)
    {
        if (_order.Count == 0)
        {
            return;
        }

        var id = _order[Math.Clamp(index, 0, _order.Count - 1)];
        if (toggle)
        {
            Focus = id;
            return;
        }

        if (shift)
        {
            Anchor ??= Focus ?? id;
            _selected.Clear();
            _selected.UnionWith(Range(Anchor, id));
            Focus = id;
            return;
        }

        Click(id, shift: false, toggle: false);
    }

    public void ToggleFocused()
    {
        if (Focus is not null)
        {
            Click(Focus, shift: false, toggle: true);
        }
    }

    public void SelectAll()
    {
        _selected.UnionWith(_order);
        Anchor ??= _order.Count > 0 ? _order[0] : null;
    }

    public void Clear()
    {
        _selected.Clear();
        Anchor = null;
    }

    private int IndexOf(string id)
    {
        for (var i = 0; i < _order.Count; i++)
        {
            if (_order[i] == id)
            {
                return i;
            }
        }

        return -1;
    }

    private IEnumerable<string> Range(string from, string to)
    {
        var a = IndexOf(from);
        var b = IndexOf(to);
        if (a < 0 || b < 0)
        {
            return [to];
        }

        var (start, end) = a <= b ? (a, b) : (b, a);
        return _order.Skip(start).Take(end - start + 1);
    }
}
