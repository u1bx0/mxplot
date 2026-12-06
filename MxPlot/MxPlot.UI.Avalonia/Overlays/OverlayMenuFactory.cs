using Avalonia.Controls;
using Avalonia.Media;
using MxPlot.UI.Avalonia.Helpers;

namespace MxPlot.UI.Avalonia.Overlays
{
    /// <summary>
    /// Builds the menu items of an <see cref="OverlayMenuEntry"/>, for a host that shows the context menu of an overlay.
    /// </summary>
    public static class OverlayMenuFactory
    {
        /// <summary>
        /// Creates the item of <paramref name="entry"/> with its children, or <see langword="null"/> when the entry is hidden.
        /// A separator entry gives a <see cref="Separator"/>.
        /// </summary>
        public static Control? Create(OverlayMenuEntry entry)
        {
            if (entry.IsSeparator) return new Separator();
            if (!entry.IsVisible) return null;

            var item = new MenuItem { Header = entry.Header, FontSize = 11 };
            if (entry.Icon != null)
                item.Icon = MakeIconSlot(entry.Icon);
            if (entry.Tooltip != null)
                ToolTip.SetTip(item, entry.Tooltip);

            if (entry.Children != null)
            {
                foreach (var child in entry.Children)
                {
                    var built = Create(child);
                    if (built != null) item.Items.Add(built);
                }
            }
            else
            {
                if (entry.IsChecked)
                {
                    item.ToggleType = MenuItemToggleType.Radio;
                    item.IsChecked = true;
                }
                item.Click += (_, _) => entry.Handler?.Invoke();
            }
            return item;
        }

        internal static PathIcon MakeIconSlot(Geometry icon) => MenuIcons.CreateIcon(icon);
    }
}
