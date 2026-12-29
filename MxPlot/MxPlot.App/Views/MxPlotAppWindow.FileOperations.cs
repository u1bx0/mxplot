using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using MxPlot.App.Services;
using MxPlot.App.ViewModels;
using MxPlot.Core.IO.Formats;
using MxPlot.Extensions.Images;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace MxPlot.App.Views
{
    public partial class MxPlotAppWindow
    {
        // ── File open helpers ────────────────────────────────────────────

        /// <summary>
        /// Temporarily suspends <see cref="Window.Topmost"/> while awaiting a dialog so that
        /// the dialog is not obscured by the always-on-top main window.
        /// </summary>
        private async Task<T> WithTopmostSuspended<T>(
            System.Func<Task<T>> action)
        {
            bool wasTopmost = Topmost;
            Topmost = false;
            try { return await action(); }
            finally { Topmost = wasTopmost; }
        }

        /// <summary>
        /// Places a newly created plot window in the wider side of the screen relative to
        /// this dashboard window, with a cascade offset so multiple windows don't stack exactly.
        /// When there is no managed window yet and overlap avoidance is enabled, the dashboard
        /// first moves to the left edge of the working area (keeping its height), so that the
        /// new window and the following ones open to its right.
        /// </summary>
        private void PositionNewWindow(Window window, int windowIndex)
        {
            const double Gap = 16.0;
            const double CascadeStep = 28.0;

            // Find the screen that contains this dashboard window.
            var screen = Screens.All.FirstOrDefault(s =>
                Position.X >= s.Bounds.X && Position.X < s.Bounds.X + s.Bounds.Width &&
                Position.Y >= s.Bounds.Y && Position.Y < s.Bounds.Y + s.Bounds.Height)
                ?? Screens.Primary;
            if (screen == null) return;

            double sc = screen.Scaling;
            var wb = screen.WorkingArea;

            if (windowIndex == 0 && ViewModel.IsAvoidWindowOverlapEnabled && WindowState == WindowState.Normal)
                MxPlotAppViewModel.MoveDashboardToLeftEdge(this, screen);

            // Convert everything to DIPs for easy arithmetic.
            var screenRect = new Rect(wb.X / sc, wb.Y / sc, wb.Width / sc, wb.Height / sc);
            var dashRect = new Rect(Position.X / sc, Position.Y / sc, Bounds.Width, Bounds.Height);

            // Determine the available side: use whichever side of the dashboard is wider.
            var available = screenRect;
            if (dashRect.Intersects(screenRect))
            {
                double rightSpace = screenRect.Right - dashRect.Right - Gap;
                double leftSpace = dashRect.Left - screenRect.X - Gap;
                if (rightSpace >= leftSpace)
                    available = new Rect(dashRect.Right + Gap, screenRect.Y, rightSpace, screenRect.Height);
                else
                    available = new Rect(screenRect.X, screenRect.Y, leftSpace, screenRect.Height);
            }

            // Fallback: use full screen if the computed side is too narrow.
            if (available.Width < 200 || available.Height < 200)
                available = screenRect;

            // Cascade: wrap within the available region so windows don't drift off screen.
            double maxStep = System.Math.Max(0, System.Math.Min(available.Width, available.Height) - 200);
            double step = maxStep > 0 ? CascadeStep * windowIndex % maxStep : 0;

            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Position = new PixelPoint(
                (int)((available.X + Gap / 2 + step) * sc),
                (int)((available.Y + Gap / 2 + step) * sc));
        }

        /// <summary>Shows the file picker dialog and loads selected files.</summary>
        private async Task OpenFileViaDialogAsync()
        {
            var descriptors = FormatRegistry.ReaderDescriptors;
            var perFormat = descriptors
                .Select(d => new FilePickerFileType(d.FormatName) { Patterns = d.DialogPatterns.ToList() })
                .ToList();

            var allPatterns = descriptors.SelectMany(d => d.DialogPatterns).Distinct().ToList();
            var allSupported = new FilePickerFileType("All Supported Files") { Patterns = allPatterns };

            var fileTypes = new List<FilePickerFileType> { allSupported };
            fileTypes.AddRange(perFormat);
            fileTypes.Add(FilePickerFileTypes.All);

            var files = await WithTopmostSuspended(() =>
                StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Open File",
                    AllowMultiple = true,
                    FileTypeFilter = fileTypes,
                }));

            foreach (var file in files)
            {
                var path = file.TryGetLocalPath();
                if (path != null)
                    await ViewModel.LoadAndOpenFileAsync(path, this);
            }
        }

        /// <summary>
        /// Chooses the loading mode through <see cref="LoadingModePolicy"/>, asking the user when the
        /// policy leaves the choice open, or for any file when <paramref name="forcePrompt"/> is set
        /// (Shift held during drag-drop). Formats that don't implement <see cref="IVirtualLoadable"/>
        /// always load InMemory — there is nothing to choose, so the prompt is skipped even when forced.
        /// Returns null if the user cancels.
        /// </summary>
        internal async Task<LoadingMode?> ResolveLoadingModeAsync(string path, bool forcePrompt = false)
        {
            var fileInfo = new FileInfo(path);
            if (!fileInfo.Exists)
                return LoadingMode.Auto;

            var reader = FormatRegistry.CreateReader(path);
            if (reader is not IVirtualLoadable loadable)
                return LoadingMode.InMemory;

            // Reads only the file's structure (IFD chain for TIFF), but that is still I/O.
            var probe = await Task.Run(() => loadable.ProbeVirtualLoad(path));
            var decided = LoadingModePolicy.Decide(probe, fileInfo.Length, forcePrompt);
            if (decided != null)
                return decided;

            return await WithTopmostSuspended(() =>
                LoadingModeDialog.ShowAsync(this, Path.GetFileName(path), fileInfo.Length));
        }

        /// <summary>
        /// For a file no registered reader matches: if its content is a table of numbers in text form,
        /// asks the user whether to open it as such. Returns null if the user cancels.
        /// </summary>
        /// <exception cref="NotSupportedException">The file is not a text table.</exception>
        internal async Task<IMatrixDataReader?> ResolveTextReaderAsync(string path)
        {
            var (lines, detected) = await Task.Run(() =>
            {
                var sample = CsvLayout.ReadSample(path);
                return (sample, sample == null ? null : CsvLayout.Detect(sample));
            });
            if (lines == null || detected == null)
            {
                var extension = Path.GetExtension(path);
                var type = extension.Length > 0 ? $"'{extension}' is not a supported file type" : "The file type is unknown";
                throw new NotSupportedException($"{type}, and the content is not a table of numbers.");
            }

            var layout = await WithTopmostSuspended(() =>
                TextDataDialog.ShowAsync(this, Path.GetFileName(path), lines, detected));
            return layout == null ? null : new CsvFormat { Layout = layout };
        }

        /// <summary>
        /// Chooses how an animated GIF or WebP is read. Within the reader's size limit
        /// (<see cref="ImageLoader.BitmapImageFormat.MaxAnimationBytes"/>) every frame is read without
        /// asking; above it the user chooses between every frame and the first frame only. Still
        /// images are never asked about. Returns null if the user cancels.
        /// </summary>
        internal async Task<ImageLoader.AnimationReadMode?> ResolveAnimationModeAsync(
            string path, ImageLoader.BitmapImageFormat reader)
        {
            // Reads only the header, but that is still I/O.
            var info = await Task.Run(() => ImageLoader.InspectAnimation(path));
            if (info == null || info.EstimatedBytes <= reader.MaxAnimationBytes)
                return reader.AnimationMode;

            long available = System.GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            return await WithTopmostSuspended(() =>
                AnimationLoadDialog.ShowAsync(this, Path.GetFileName(path), info, available));
        }
    }
}
