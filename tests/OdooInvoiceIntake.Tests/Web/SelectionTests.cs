using OdooInvoiceIntake.Web.Services;

namespace OdooInvoiceIntake.Tests.Web;

public sealed class SelectionTests
{
    private static Selection Over(params string[] ids)
    {
        var selection = new Selection();
        selection.Reset(ids);
        return selection;
    }

    [Fact]
    public void A_click_selects_only_that_item()
    {
        var selection = Over("a", "b", "c");
        selection.Click("a", shift: false, toggle: false);
        selection.Click("b", shift: false, toggle: false);

        Assert.Equal(["b"], selection.Ids);
        Assert.Equal("b", selection.Anchor);
    }

    [Fact]
    public void Shift_selects_the_range_from_the_anchor_in_either_direction()
    {
        var selection = Over("a", "b", "c", "d", "e");
        selection.Click("d", shift: false, toggle: false);
        selection.Click("b", shift: true, toggle: false);
        Assert.Equal(["b", "c", "d"], selection.Ids);

        selection.Click("e", shift: true, toggle: false);
        Assert.Equal(["d", "e"], selection.Ids);
    }

    [Fact]
    public void Cmd_toggles_and_moves_the_anchor()
    {
        var selection = Over("a", "b", "c", "d");
        selection.Click("a", shift: false, toggle: false);
        selection.Click("c", shift: false, toggle: true);
        Assert.Equal(["a", "c"], selection.Ids);

        selection.Click("a", shift: false, toggle: true);
        Assert.Equal(["c"], selection.Ids);
        Assert.Equal("a", selection.Anchor);
    }

    [Fact]
    public void Shift_with_cmd_adds_a_range_to_the_selection()
    {
        var selection = Over("a", "b", "c", "d", "e");
        selection.Click("a", shift: false, toggle: false);
        selection.Click("d", shift: false, toggle: true);
        selection.Click("e", shift: true, toggle: true);

        Assert.Equal(["a", "d", "e"], selection.Ids);
    }

    [Fact]
    public void Arrow_keys_move_the_selection_and_shift_extends_it()
    {
        var selection = Over("a", "b", "c", "d");
        selection.Move(1, shift: false, toggle: false);
        Assert.Equal(["a"], selection.Ids);

        selection.Move(1, shift: false, toggle: false);
        selection.Move(1, shift: true, toggle: false);
        selection.Move(1, shift: true, toggle: false);
        Assert.Equal(["b", "c", "d"], selection.Ids);

        selection.Move(1, shift: false, toggle: false);
        Assert.Equal(["d"], selection.Ids);
    }

    [Fact]
    public void Cmd_with_arrows_moves_the_focus_only_and_space_toggles()
    {
        var selection = Over("a", "b", "c");
        selection.Click("a", shift: false, toggle: false);
        selection.Move(2, shift: false, toggle: true);
        Assert.Equal("c", selection.Focus);
        Assert.Equal(["a"], selection.Ids);

        selection.ToggleFocused();
        Assert.Equal(["a", "c"], selection.Ids);
    }

    [Fact]
    public void Home_end_and_select_all()
    {
        var selection = Over("a", "b", "c");
        selection.End(shift: false);
        Assert.Equal(["c"], selection.Ids);

        selection.Home(shift: true);
        Assert.Equal(["a", "b", "c"], selection.Ids);

        selection.Clear();
        selection.SelectAll();
        Assert.Equal(3, selection.Count);
    }

    [Fact]
    public void A_right_click_keeps_a_selection_that_holds_the_item()
    {
        var selection = Over("a", "b", "c");
        selection.Click("a", shift: false, toggle: false);
        selection.Click("b", shift: true, toggle: false);

        selection.ContextClick("b");
        Assert.Equal(["a", "b"], selection.Ids);

        selection.ContextClick("c");
        Assert.Equal(["c"], selection.Ids);
    }

    [Fact]
    public void A_refresh_keeps_only_the_items_still_shown()
    {
        var selection = Over("a", "b", "c");
        selection.SelectAll();
        selection.Reset(["c", "d"]);

        Assert.Equal(["c"], selection.Ids);
    }

    [Fact]
    public void Ranges_always_match_a_contiguous_slice() =>
        Gen.Int[0, 9].Select(Gen.Int[0, 9]).Sample((from, to) =>
        {
            var ids = Enumerable.Range(0, 10).Select(i => $"i{i}").ToArray();
            var selection = Over(ids);
            selection.Click(ids[from], shift: false, toggle: false);
            selection.Click(ids[to], shift: true, toggle: false);
            var expected = ids[Math.Min(from, to)..(Math.Max(from, to) + 1)];
            return selection.Ids.SequenceEqual(expected);
        });
}
