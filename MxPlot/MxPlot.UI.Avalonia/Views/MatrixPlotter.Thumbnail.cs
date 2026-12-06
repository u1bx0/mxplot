using Avalonia.Media.Imaging;
using Avalonia.Threading;
using System;
using System.Threading.Tasks;

namespace MxPlot.UI.Avalonia.Views
{
    public partial class MatrixPlotter : IThumbnailSource
    {
        private EventHandler? _thumbnailInvalidated;
        private bool _thumbnailPending;

        /// <summary>
        /// Raised on the UI thread after the displayed bitmap has been updated. Updates that arrive together are
        /// reported once, after they have been processed. Subscribe to <see cref="ViewUpdated"/> instead to be told
        /// of every update.
        /// </summary>
        public event EventHandler? ThumbnailInvalidated
        {
            add
            {
                if (_thumbnailInvalidated == null) ViewUpdated += OnViewUpdatedForThumbnail;
                _thumbnailInvalidated += value;
            }
            remove
            {
                _thumbnailInvalidated -= value;
                if (_thumbnailInvalidated == null) ViewUpdated -= OnViewUpdatedForThumbnail;
            }
        }

        private void OnViewUpdatedForThumbnail(object? sender, EventArgs e)
        {
            if (_thumbnailPending) return;
            _thumbnailPending = true;
            // After the redraw that caused the update, and after the other updates queued with it.
            Dispatcher.UIThread.Post(() =>
            {
                _thumbnailPending = false;
                _thumbnailInvalidated?.Invoke(this, EventArgs.Empty);
            }, DispatcherPriority.Background);
        }

        /// <inheritdoc/>
        public Task<Bitmap?> CaptureThumbnailAsync(int maxSize) => Task.FromResult(CaptureThumbnail(maxSize));
    }
}
