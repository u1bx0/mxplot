using Avalonia.Media;
using MxPlot.UI.Avalonia.Views;

namespace MxPlot.UI.Avalonia.Features
{
    /// <summary>Where a feature's menu item appears in the <see cref="MatrixPlotter"/> menu.</summary>
    public enum FeatureMenuLocation
    {
        /// <summary>The View group of the Data tab.</summary>
        DataView,
    }

    /// <summary>
    /// Enhances <see cref="MatrixPlotter"/> windows, including their UI, with something that starts from a window,
    /// such as another kind of viewer; it is offered as a menu item.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A feature receives the window itself and uses its public API. A plugin
    /// (<see cref="Plugins.IMatrixPlotterPlugin"/>) is for processing the data of a window through a context.
    /// </para>
    /// <para>
    /// Register an instance with <see cref="MatrixPlotterFeatureRegistry.Add"/>, or load an assembly with
    /// <see cref="MatrixPlotterFeatureRegistry.LoadFromAssembly"/>. One instance serves every window.
    /// </para>
    /// </remarks>
    public interface IMatrixPlotterFeature
    {
        /// <summary>The text of the menu item.</summary>
        string Label { get; }

        /// <summary>Where the menu item appears.</summary>
        FeatureMenuLocation Location { get; }

        /// <summary>The icon of the menu item, or <see langword="null"/> for none.</summary>
        Geometry? Icon => null;

        /// <summary>A short description shown as the tooltip of the enabled menu item.</summary>
        string? Description => null;

        /// <summary>
        /// Why the feature cannot be used on <paramref name="plotter"/> as it is now, shown as the tooltip of the
        /// disabled menu item; <see langword="null"/> when it can be used. Called on the UI thread while the menu
        /// is built, so it must return quickly.
        /// </summary>
        string? WhyUnavailable(MatrixPlotter plotter);

        /// <summary>Runs the feature for <paramref name="plotter"/>. Called on the UI thread.</summary>
        void Open(MatrixPlotter plotter);
    }
}
