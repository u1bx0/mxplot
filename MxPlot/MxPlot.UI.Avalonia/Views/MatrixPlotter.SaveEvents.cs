using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace MxPlot.UI.Avalonia.Views
{
    /// <summary>Data of <see cref="MatrixPlotter.Saving"/>.</summary>
    public sealed class SavingEventArgs : CancelEventArgs
    {
        internal SavingEventArgs(string path) => Path = path;

        /// <summary>The file about to be written.</summary>
        public string Path { get; }

        /// <summary>
        /// Why the save is canceled. When <see cref="CancelEventArgs.Cancel"/> is <c>true</c>, the
        /// window shows this text to the user; when it is <c>null</c> or empty, nothing is shown.
        /// </summary>
        public string? Reason { get; set; }
    }

    /// <summary>Data of <see cref="MatrixPlotter.Saved"/>.</summary>
    public sealed class SavedEventArgs : EventArgs
    {
        internal SavedEventArgs(string path, Exception? error)
        {
            Path = path;
            Error = error;
        }

        /// <summary>The file that was being written.</summary>
        public string Path { get; }

        /// <summary>
        /// <c>null</c> when the file was saved; otherwise what stopped the save. It is an
        /// <see cref="OperationCanceledException"/> when the token passed to
        /// <see cref="MatrixPlotter.SaveAsAsync"/> was canceled before writing started. A write in
        /// progress is not interrupted.
        /// </summary>
        public Exception? Error { get; }
    }

    public partial class MatrixPlotter
    {
        /// <summary>
        /// Raised on the UI thread just before this window, or a linked child window, writes its data
        /// to a file. The sender is the window that saves. Set <see cref="CancelEventArgs.Cancel"/>
        /// to stop the save, for example while the host is rewriting the data. Image and video
        /// exports do not raise it.
        /// </summary>
        public event EventHandler<SavingEventArgs>? Saving;

        /// <summary>
        /// Raised on the UI thread when a write announced by <see cref="Saving"/> has ended, whether
        /// it succeeded or not. It is raised exactly once for each save that <see cref="Saving"/> did
        /// not cancel, also when the window was closed meanwhile.
        /// </summary>
        public event EventHandler<SavedEventArgs>? Saved;

        // The windows that linked this one with LinkRefresh.
        private readonly List<MatrixPlotter> _linkedParents = [];

        // This window and every window it is linked under. Taken once per save, because closing a
        // window removes the link while its save goes on.
        private List<MatrixPlotter> SaveEventTargets()
        {
            List<MatrixPlotter> targets = [this];
            for (int i = 0; i < targets.Count; i++)
                foreach (var parent in targets[i]._linkedParents)
                    if (!targets.Contains(parent)) targets.Add(parent);
            return targets;
        }
    }
}
