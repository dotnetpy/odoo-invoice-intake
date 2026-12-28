using Microsoft.FluentUI.AspNetCore.Components;

namespace OdooInvoiceIntake.Web.Components;

/// <summary>One command of a command bar or menu.</summary>
public sealed record MenuEntry(string Label, Icon Icon, Func<Task> Run)
{
    /// <summary>Shown with a check mark, for sort and filter choices.</summary>
    public bool? Checked { get; init; }

    /// <summary>Destructive: shown apart.</summary>
    public bool Danger { get; init; }
}
