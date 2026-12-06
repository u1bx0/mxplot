using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MxPlot.Core;
using MxPlot.UI.Avalonia.Commands;
using MxPlot.UI.Avalonia.Helpers;
using System.Threading.Tasks;

namespace MxPlot.UI.Avalonia.Views
{
    /// <summary>
    /// Modal dialog for converting the current Channel axis to grayscale.
    /// Returns the dialog's checkboxes on OK, or <c>null</c> on cancel.
    /// </summary>
    internal sealed class GrayscaleDialog : ProcessingDialogBase
    {
        internal static Task<RunChoices?> ShowAsync(Window owner, bool isReplaceBlocked = false, IMatrixData? src = null)
        {
            var dlg = new GrayscaleDialog(isReplaceBlocked, src);
            return dlg.ShowDialog<RunChoices?>(owner);
        }

        private GrayscaleDialog(bool isReplaceBlocked, IMatrixData? src)
            : base("Convert to Grayscale", width: 320, isReplaceBlocked: isReplaceBlocked, src: src)
        {
            var mainContent = new StackPanel { Spacing = 4 };
            mainContent.Children.Add(new TextBlock
            {
                Text = "Convert the Channel axis to a single grayscale frame. \r\nThe result opens in a new window by default.",
                FontSize = 11,
            });
            
            FinalizeContent(mainContent, onOk: () => Close(ReadChoices()), okLabel: "Apply");
        }
    }
}
