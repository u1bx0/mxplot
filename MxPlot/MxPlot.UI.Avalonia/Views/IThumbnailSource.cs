using Avalonia.Media.Imaging;
using System;
using System.Threading.Tasks;

namespace MxPlot.UI.Avalonia.Views
{
    /// <summary>
    /// Implemented by a window that draws its own preview image, such as the thumbnail a host application shows
    /// in a list of windows. The host asks for an image when <see cref="ThumbnailInvalidated"/> is raised.
    /// </summary>
    public interface IThumbnailSource
    {
        /// <summary>
        /// Draws the current content as an image whose longer side is at most <paramref name="maxSize"/> pixels.
        /// Returns <see langword="null"/> when the window has nothing to show yet or cannot draw at the moment, for
        /// example while it is hidden. Call on the UI thread.
        /// </summary>
        Task<Bitmap?> CaptureThumbnailAsync(int maxSize);

        /// <summary>
        /// Raised, on the UI thread, when the content has changed or is first ready to be drawn. A window that changes
        /// continuously raises it once the change has settled, not for every frame.
        /// </summary>
        event EventHandler? ThumbnailInvalidated;
    }
}
