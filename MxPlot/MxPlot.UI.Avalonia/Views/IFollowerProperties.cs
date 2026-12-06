using Avalonia.Controls;
using System.Threading.Tasks;

namespace MxPlot.UI.Avalonia.Views
{
    /// <summary>
    /// The editable settings of what a linked view computes. A window that follows its source through a
    /// link carrying one offers a menu item that opens them; each time they are applied, the window is recomputed.
    /// </summary>
    internal interface IFollowerProperties
    {
        /// <summary>The text of the menu item that opens the settings, e.g. <c>Edit Formula…</c>.</summary>
        string MenuLabel { get; }

        /// <summary>
        /// Lets the user edit the settings in a modal dialog owned by <paramref name="owner"/>. The settings
        /// take effect each time the user applies them, and <paramref name="applied"/> is called right
        /// after, so that the window is recomputed; the dialog stays open for further changes and the task
        /// completes when it is closed. An applied change must leave the shape of the computed data as it was.
        /// </summary>
        Task EditAsync(Window owner, System.Action applied);
    }
}
