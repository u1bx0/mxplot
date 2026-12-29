using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MxPlot.Core;
using MxPlot.UI.Avalonia;
using MxPlot.UI.Avalonia.Views;
using MxPlot.UI.Avalonia.Rendering;
using Avalonia.Input;
using Avalonia.Interactivity;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MxPlot.App.Views;
using MxPlot.Core.IO.Formats;
using MxPlot.Extensions.Images;

namespace MxPlot.App.ViewModels
{
    /// <summary>
    /// ViewModel for the main dashboard window.
    /// Manages all plot windows (MatrixPlotter, ProfilePlotter, etc.) and provides
    /// collective operations (Tile, Sync, Close).
    /// </summary>
    public partial class MxPlotAppViewModel : ViewModelBase
    {
        public ObservableCollection<WindowListItemViewModel> ManagedWindows { get; } = [];

        [ObservableProperty]
        private bool _hasSelection;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ExportMenuHeader))]
        private bool _hasMultiSelection;

        /// <summary>True when two or more <em>visible</em> windows are selected (required for Tile and Sync).</summary>
        [ObservableProperty]
        private bool _hasVisibleMultiSelection;

        [ObservableProperty]
        private bool _hasExportableSelection;

        [ObservableProperty]
        private bool _isIconView;

        [ObservableProperty]
        private bool _isLoading;

        [ObservableProperty]
        private string _loadingMessage = string.Empty;

        /// <summary>Total frame count reported by the reader. 0 means the total is unknown (indeterminate).</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsLoadingIndeterminate))]
        private int _loadingTotal;

        [ObservableProperty]
        private int _loadingProgress;

        [ObservableProperty]
        private bool _isCancelVisible;

        public bool IsLoadingIndeterminate => _loadingTotal <= 0;

        /// <summary>Header text for the "Export as PNG" hamburger menu item, reflecting the current selection count.</summary>
        public string ExportMenuHeader => HasMultiSelection ? "Export selected as PNG…" : "Export as PNG…";

        /// <summary>Whether the OS clipboard currently holds data this app can open. Refreshed each time the hamburger menu opens.</summary>
        [ObservableProperty]
        private bool _isClipboardUsable;

        /// <summary>True while the dashboard window is pinned always-on-top regardless of focus.</summary>
        [ObservableProperty]
        private bool _isAlwaysOnTop;

        /// <summary>
        /// When true, the dashboard and plot windows automatically nudge apart (X-axis only) so they
        /// don't cover each other on activation. Backs the "Avoid Window Overlap" hamburger menu toggle.
        /// </summary>
        [ObservableProperty]
        private bool _isAvoidWindowOverlapEnabled = true;

        [RelayCommand]
        private void ToggleAvoidWindowOverlap() => IsAvoidWindowOverlapEnabled = !IsAvoidWindowOverlapEnabled;

        [RelayCommand]
        private void OpenMemoryMonitor() => MemoryMonitorWindow.ShowOrActivate();

        private CancellationTokenSource? _loadingCts;

        /// <summary>Callback set by the View to position a newly created plot window.</summary>
        internal Action<Window, int>? PositionWindowAction { get; set; }

        /// <summary>Set by the View so <see cref="TileWindows"/> can avoid the dashboard's area.</summary>
        internal Window? DashboardWindow { get; set; }

        /// <summary>Set by the View to sync list selection when a managed window is activated
        /// without an accompanying click (Alt+Tab, taskbar, or list-driven activation).</summary>
        internal Action<Window>? WindowFocusedAction { get; set; }

        /// <summary>Set by the View to apply Ctrl-aware selection when a managed window's
        /// content is actually clicked. Second parameter is whether Ctrl was held.</summary>
        internal Action<Window, bool>? WindowSelectionClickedAction { get; set; }

        /// <summary>The window whose click was just relayed via <see cref="WindowSelectionClickedAction"/>,
        /// so the deferred <see cref="WindowFocusedAction"/> fallback in <see cref="RegisterWindow"/>
        /// knows to skip it (Activated fires before PointerPressed for the same click).</summary>
        private Window? _lastClickHandledWindow;

        [RelayCommand]
        private void CancelLoading() => _loadingCts?.Cancel();

        /// <summary>True when no windows are managed; used to show the empty-state hint in the list area.</summary>
        public bool HasNoWindows => ManagedWindows.Count == 0;

        /// <summary>Newline-separated list of file extensions supported by registered readers.</summary>
        public string SupportedFormatsText =>
            string.Join("  ", FormatRegistry.ReaderDescriptors
                .SelectMany(d => d.DialogPatterns)
                .Where(p => p.StartsWith("*."))
                .Select(p => p[1..])   // "*.tif" → ".tif"
                .Distinct()
                .OrderBy(e => e));

        public MxPlotAppViewModel()
        {
            // Subscribe to PlotWindowNotifier for automatic registration of new windows
            PlotWindowNotifier.PlotWindowCreated += OnPlotWindowCreated;

            ManagedWindows.CollectionChanged += (_, e) =>
            {
                if (e.Action == NotifyCollectionChangedAction.Remove && e.OldItems != null)
                {
                    // Unsubscribe closed-window handlers
                    foreach (WindowListItemViewModel item in e.OldItems)
                        item.Window.Closed -= OnManagedWindowClosed;
                }
                OnPropertyChanged(nameof(HasNoWindows));
            };
        }

        /// <summary>
        /// Called by <see cref="PlotWindowNotifier"/> whenever any plot window is created
        /// anywhere in the application (including grandchild windows).
        /// </summary>
        private void OnPlotWindowCreated(Window window, IMatrixData? data)
        {
            // Suppress taskbar entries — all window management goes through MxPlot.App.
            // Must be set before Show() is called (called synchronously before the caller's .Show()).
            window.ShowInTaskbar = false;
            // Position the window before Show() so it opens directly in the right place.
            PositionWindowAction?.Invoke(window, ManagedWindows.Count);
            // NOTE: ConsumeParentLink is called inside RegisterWindow (posted), NOT here.
            // Reason: NotifyCreated fires synchronously from inside the child window's constructor,
            // BEFORE the caller has had a chance to call SetParentLink.
            // By the time the posted RegisterWindow executes, SetParentLink has already been called.
            Dispatcher.UIThread.Post(() => RegisterWindow(window, data));
        }

        /// <summary>Registers a window into the managed list and wires up its Closed event.</summary>
        internal void RegisterWindow(Window window, IMatrixData? data, Window? parentWindow = null)
        {
            // Avoid duplicate registration
            if (ManagedWindows.Any(m => m.Window == window)) return;

            // Consume parent link here — SetParentLink is guaranteed to have been called
            // by the time this posted method runs (it's called after the child ctor returns).
            var resolvedParent = parentWindow ?? PlotWindowNotifier.ConsumeParentLink(window);

            var item = window switch
            {
                MatrixPlotter plotter => (WindowListItemViewModel)new MatrixPlotterListItemViewModel(plotter, data),
                ProfilePlotter => new WindowListItemViewModel(window,
                                                 new Uri("avares://MxPlot/Assets/profile_plot.png")),
                _ => new WindowListItemViewModel(window),
            };

            // Wire up parent-child relationship
            var parentItem = resolvedParent is not null
                ? ManagedWindows.FirstOrDefault(m => m.Window == resolvedParent)
                : null;
            if (parentItem is not null)
            {
                item.ParentItem = parentItem;
                parentItem.ChildItems.Add(item);
            }

            window.Closed += OnManagedWindowClosed;

            // Window activation/selection sync. PointerPressed (Tunnel) fires for real clicks
            // and carries live KeyModifiers, so Ctrl-aware selection (toggle vs. exclusive-select)
            // lives there. Window.Activated also fires for non-click activations (Alt+Tab,
            // taskbar, or the dashboard list itself calling Window.Activate()) where no modifier
            // state exists; empirically Activated always fires BEFORE PointerPressed for a real
            // click on this platform, so its fallback is posted (deferred) and skipped whenever
            // a PointerPressed on the same window has just been handled — otherwise the plain
            // fallback select would apply first and then get redundantly overridden.
            window.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
            {
                _lastClickHandledWindow = window;
                WindowSelectionClickedAction?.Invoke(window, e.KeyModifiers.HasFlag(KeyModifiers.Control));

                // The mark is for the Activated that comes with this click, and nothing else. A click in a
                // window that is already active brings no Activated to consume it, and a mark left behind
                // would swallow a later, automatic activation of this window (e.g. after another window
                // was closed), which then selects nothing in the list. Background is below the priority
                // the Activated handler posts at, so a click's own Activated sees the mark first.
                Dispatcher.UIThread.Post(() =>
                {
                    if (_lastClickHandledWindow == window) _lastClickHandledWindow = null;
                }, DispatcherPriority.Background);
            }, RoutingStrategies.Tunnel);
            window.Activated += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                if (_lastClickHandledWindow == window) { _lastClickHandledWindow = null; return; }
                WindowFocusedAction?.Invoke(window);
            });

            // Tab / Shift+Tab during inline rename: commit current name and move to next/prev item.
            EventHandler<bool> onNav = (sender, forward) =>
            {
                if (sender is not WindowListItemViewModel current) return;
                int idx = ManagedWindows.IndexOf(current);
                if (idx < 0) return;
                int count = ManagedWindows.Count;
                int next = forward
                    ? (idx + 1) % count
                    : (idx - 1 + count) % count;
                ManagedWindows[next].RenameCommand.Execute(null);
            };
            item.RenameNavigationRequested += onNav;
            window.Closed += (_, _) => item.RenameNavigationRequested -= onNav;

            // Insert after the parent's subtree, or append at root level.
            if (parentItem is not null)
                ManagedWindows.Insert(FindSubtreeEndIndex(parentItem) + 1, item);
            else
                ManagedWindows.Add(item);
        }

        /// <summary>
        /// Returns the index of the last item in <paramref name="root"/>'s subtree
        /// within <see cref="ManagedWindows"/>.
        /// </summary>
        private int FindSubtreeEndIndex(WindowListItemViewModel root)
        {
            int rootIdx = ManagedWindows.IndexOf(root);
            if (rootIdx < 0) return ManagedWindows.Count - 1;
            int last = rootIdx;
            for (int i = rootIdx + 1; i < ManagedWindows.Count; i++)
            {
                if (IsDescendant(ManagedWindows[i], root)) last = i;
                else break;
            }
            return last;
        }

        private static bool IsDescendant(WindowListItemViewModel item, WindowListItemViewModel ancestor)
        {
            var p = item.ParentItem;
            while (p is not null)
            {
                if (p == ancestor) return true;
                p = p.ParentItem;
            }
            return false;
        }

        private void OnManagedWindowClosed(object? sender, EventArgs e)
        {
            if (sender is not Window w) return;
            Dispatcher.UIThread.Post(() =>
            {
                var item = ManagedWindows.FirstOrDefault(m => m.Window == w);
                if (item == null) return; // already removed (e.g. by a parent cascade)
                RemoveSubtree(item);
                RefreshSelectionState();
            });
        }

        /// <summary>
        /// Recursively closes and removes <paramref name="item"/> and all its descendants
        /// from <see cref="ManagedWindows"/>.
        /// Children are closed depth-first; each child's <see cref="OnManagedWindowClosed"/>
        /// subscription is removed before <see cref="Window.Close"/> is called to prevent
        /// double-processing.
        /// </summary>
        private void RemoveSubtree(WindowListItemViewModel item)
        {
            foreach (var child in item.ChildItems.ToArray())
            {
                child.Window.Closed -= OnManagedWindowClosed;
                child.Window.Close();
                RemoveSubtree(child);
            }
            item.ChildItems.Clear();
            item.ParentItem?.ChildItems.Remove(item);
            ManagedWindows.Remove(item);
        }

        // ── Sort ──────────────────────────────────────────────────────────────────

        /// <summary>
        /// Ascending/descending toggle state for the root-level sibling group. Holds the direction
        /// the *next* sort will apply, so repeated invocations flip ascending/descending like a
        /// clicked column header.
        /// </summary>
        private bool _nextRootSortAscending = true;

        /// <summary>
        /// Per-scope ascending/descending toggle state for non-root sibling groups, keyed by the
        /// parent item that owns them. Reference-type dictionary keys cannot be <c>null</c>, so the
        /// root-level scope is tracked separately via <see cref="_nextRootSortAscending"/> instead.
        /// </summary>
        private readonly Dictionary<WindowListItemViewModel, bool> _nextChildSortAscending = new();

        /// <summary>
        /// The sibling group that "Sort by Name" would act on for <paramref name="clicked"/>:
        /// its parent's <see cref="WindowListItemViewModel.ChildItems"/>, or the root-level
        /// windows (<see cref="WindowListItemViewModel.ParentItem"/> is <c>null</c>) if it has none.
        /// </summary>
        private List<WindowListItemViewModel> GetSortSiblings(WindowListItemViewModel clicked) =>
            clicked.ParentItem is { } parent
                ? parent.ChildItems.ToList()
                : ManagedWindows.Where(m => m.ParentItem is null).ToList();

        /// <summary>Whether sorting is meaningful for <paramref name="clicked"/>'s scope (2+ siblings).</summary>
        internal bool CanSortSiblings(WindowListItemViewModel clicked) => GetSortSiblings(clicked).Count >= 2;

        /// <summary>
        /// Whether the next "Sort by Name" invocation for <paramref name="clicked"/>'s scope will
        /// sort ascending. Used by the context menu to label the direction before it is clicked.
        /// </summary>
        internal bool NextSortIsAscending(WindowListItemViewModel clicked) =>
            clicked.ParentItem is { } parent
                ? !_nextChildSortAscending.TryGetValue(parent, out var asc) || asc
                : _nextRootSortAscending;

        /// <summary>
        /// Sorts, by name, only the sibling group containing <paramref name="clicked"/> — i.e. the
        /// children of <paramref name="clicked"/>'s parent, or the root-level windows if it has none.
        /// Other hierarchy levels and other linked groups are left untouched. Each sibling moves as
        /// a block together with its own descendant subtree, so linked (child) windows always stay
        /// directly after their parent. Toggles ascending/descending on repeated calls for the same scope.
        /// </summary>
        internal void SortSiblingsByName(WindowListItemViewModel clicked)
        {
            var parent = clicked.ParentItem;
            var siblings = GetSortSiblings(clicked);
            if (siblings.Count < 2) return;

            bool ascending = NextSortIsAscending(clicked);
            if (parent is not null) _nextChildSortAscending[parent] = !ascending;
            else _nextRootSortAscending = !ascending;

            var ordered = ascending
                ? siblings.OrderBy(s => s.FileName, StringComparer.OrdinalIgnoreCase).ToList()
                : siblings.OrderByDescending(s => s.FileName, StringComparer.OrdinalIgnoreCase).ToList();

            ApplySiblingOrder(parent, ordered);
        }

        /// <summary>
        /// Rearranges <see cref="ManagedWindows"/> so that <paramref name="ordered"/> — one complete
        /// sibling group in its new order — occupies consecutive positions starting right after
        /// <paramref name="parent"/>, or at index 0 for the root-level group. Each sibling is
        /// repositioned as a whole block together with its own descendant subtree, so linked (child)
        /// windows always stay directly after their parent. <c>ChildItems</c> is kept in step with
        /// the new order.
        /// </summary>
        /// <remarks>
        /// Uses <see cref="ObservableCollection{T}.Move"/>, never Remove+Insert: Move raises a single
        /// "Move" change rather than "Remove"+"Add", so it does not trip the CollectionChanged handler
        /// in the constructor that unsubscribes <c>Window.Closed</c> on Remove. A Remove+Insert pair
        /// here would silently detach that handler from every moved window, leaving it stuck in the
        /// list when it is closed.
        /// </remarks>
        private void ApplySiblingOrder(WindowListItemViewModel? parent, List<WindowListItemViewModel> ordered)
        {
            int insertAt = parent is not null ? ManagedWindows.IndexOf(parent) + 1 : 0;
            foreach (var sib in ordered)
            {
                int blockStart = ManagedWindows.IndexOf(sib);
                int blockEnd = FindSubtreeEndIndex(sib);
                int blockLen = blockEnd - blockStart + 1;

                // Snapshot the block's members before moving any of them — moving one shifts
                // the indices of the others, so each member's position is re-resolved just
                // before its own Move rather than computed from the original blockStart.
                var blockMembers = new List<WindowListItemViewModel>(blockLen);
                for (int i = 0; i < blockLen; i++) blockMembers.Add(ManagedWindows[blockStart + i]);

                foreach (var member in blockMembers)
                {
                    ManagedWindows.Move(ManagedWindows.IndexOf(member), insertAt);
                    insertAt++;
                }
            }

            if (parent is not null)
            {
                parent.ChildItems.Clear();
                parent.ChildItems.AddRange(ordered);
            }
        }

        /// <summary>
        /// The sibling group <paramref name="item"/> belongs to, in the order the list displays it:
        /// every item sharing its <see cref="WindowListItemViewModel.ParentItem"/>, or all root-level
        /// windows when it has none. Read from <see cref="ManagedWindows"/> rather than from
        /// <c>ChildItems</c> so the order always matches what is on screen.
        /// </summary>
        internal List<WindowListItemViewModel> GetVisualSiblings(WindowListItemViewModel item) =>
            ManagedWindows.Where(m => m.ParentItem == item.ParentItem).ToList();

        /// <summary>
        /// Moves <paramref name="item"/>, together with its descendant subtree, into
        /// <paramref name="slot"/> of its own sibling group. <paramref name="slot"/> is a gap index
        /// counted with the item still in place: <c>0</c> is before the first sibling and
        /// <c>Count</c> is after the last, so the gaps immediately before and after the item itself
        /// both leave the order unchanged.
        /// </summary>
        /// <remarks>
        /// Reordering is confined to a single sibling group, matching <see cref="SortSiblingsByName"/>:
        /// an item can never be moved into another parent's children, which keeps every child directly
        /// below its own parent.
        /// </remarks>
        /// <returns><see langword="true"/> when the order actually changed.</returns>
        internal bool MoveSiblingToSlot(WindowListItemViewModel item, int slot)
        {
            var siblings = GetVisualSiblings(item);
            int from = siblings.IndexOf(item);
            if (from < 0) return false;

            slot = Math.Clamp(slot, 0, siblings.Count);
            if (slot == from || slot == from + 1) return false;

            int to = slot > from ? slot - 1 : slot; // index once the item has been lifted out
            siblings.RemoveAt(from);
            siblings.Insert(to, item);
            ApplySiblingOrder(item.ParentItem, siblings);
            return true;
        }

        /// <summary>
        /// Loads a file via <see cref="FormatRegistry"/> and opens it in a new <see cref="MatrixPlotter"/>.
        /// Called from code-behind after file dialog or drag-and-drop.
        /// </summary>
        /// <param name="path">Full path of the file to load.</param>
        /// <param name="owner">Dashboard window used as the dialog owner and topmost-suspension anchor.</param>
        /// <param name="forceLoadingPrompt">
        /// When true, always asks the user to choose InMemory vs Virtual loading, even below the
        /// large-file threshold. Set from drag-drop when Shift is held at drop time.
        /// </param>
        internal async Task LoadAndOpenFileAsync(string path, Views.MxPlotAppWindow owner, bool forceLoadingPrompt = false)
        {
            var fileName = Path.GetFileName(path);
            try
            {
                var mode = await owner.ResolveLoadingModeAsync(path, forceLoadingPrompt);
                if (mode == null) return; // user cancelled

                var loadMode = mode.Value;

                var reader = FormatRegistry.CreateReader(path)
                    ?? await owner.ResolveTextReaderAsync(path);
                if (reader == null) return; // user cancelled

                // A large GIF / animated WebP expands to far more memory than its file size suggests,
                // so the user chooses between every frame and the first frame only.
                if (reader is ImageLoader.BitmapImageFormat bitmapReader)
                {
                    var animation = await owner.ResolveAnimationModeAsync(path, bitmapReader);
                    if (animation == null) return; // user cancelled
                    bitmapReader.AnimationMode = animation.Value;
                }

                // Show progress overlay while the file is being read.
                _loadingCts = new CancellationTokenSource();
                IsLoading = true;
                LoadingMessage = $"Loading  {fileName}…";

                // Progress<int> captures the UI SynchronizationContext at construction time,
                // so the callback is automatically marshalled back to the UI thread.
                int totalFrames = 0;
                var progress = new Progress<int>(value =>
                {
                    if (value < 0)
                    {
                        // Negative: reader is reporting the total frame count.
                        totalFrames = -value;
                        LoadingTotal = totalFrames;
                        LoadingProgress = 0;
                        LoadingMessage = $"Loading  {fileName}…  0 / {totalFrames}";
                    }
                    else if (value < totalFrames)
                    {
                        // 0-based index of the frame just completed.
                        LoadingProgress = value + 1;
                        LoadingMessage = $"Loading  {fileName}…  {LoadingProgress} / {totalFrames}";
                    }
                    // Final positive report (value == totalFrames) is swallowed here;
                    // the finally block clears LoadingMessage.
                });

                if (reader is IVirtualLoadable vl) vl.LoadingMode = loadMode;
                if (reader is IProgressReportable p) p.ProgressReporter = progress;

                var ct = _loadingCts.Token;
                IsCancelVisible = reader.IsCancellable;
                if (reader.IsCancellable) reader.CancellationToken = ct;

                var data = await Task.Run(() => reader.Read(path), ct);

                // MatrixPlotter.Create fires PlotWindowNotifier → auto-registered
                MatrixPlotter.Create(data, ColorThemes.Grayscale, fileName, path).Show();
            }
            catch (OperationCanceledException)
            {
                // User cancelled loading — no error dialog needed.
            }
            catch (Exception ex)
            {
                await owner.ShowErrorAsync($"Failed to open '{fileName}':\n{ex.Message}");
            }
            finally
            {
                IsLoading = false;
                IsCancelVisible = false;
                LoadingMessage = string.Empty;
                LoadingTotal = 0;
                LoadingProgress = 0;
                _loadingCts?.Dispose();
                _loadingCts = null;
            }
        }

        // ── Commands ─────────────────────────────────────────────────────

        [RelayCommand]
        private void TileWindows()
        {
            var selected = ManagedWindows.Where(m => m.IsSelected && m.IsWindowVisible).ToList();
            if (selected.Count == 0) return;

            var windows = selected.Select(m => m.Window).ToList();
            var screen = windows[0].Screens.ScreenFromWindow(windows[0])
                       ?? windows[0].Screens.Primary;
            if (screen == null) return;

            if (DashboardWindow is { WindowState: WindowState.Normal } dashboard)
                MoveDashboardToLeftEdge(dashboard, screen);

            SmartTileWindows(windows, DashboardWindow, screen);
        }

        /// <summary>
        /// Docks the dashboard near the left edge of <paramref name="screen"/>'s working area, which
        /// excludes a taskbar docked there. The height is kept, clamped into the working area in case
        /// the dashboard comes from another screen.
        /// </summary>
        internal static void MoveDashboardToLeftEdge(Window dashboard, Avalonia.Platform.Screen screen)
        {
            const double LeftMargin = 16.0;

            var wb = screen.WorkingArea;
            int height = (int)(dashboard.Bounds.Height * screen.Scaling);
            int maxY = Math.Max(wb.Y, wb.Y + wb.Height - height);
            dashboard.Position = new PixelPoint(
                wb.X + (int)(LeftMargin * screen.Scaling),
                Math.Clamp(dashboard.Position.Y, wb.Y, maxY));
        }

        private static void SmartTileWindows(IList<Window> windows, Window? dashboardWindow, Avalonia.Platform.Screen screen)
        {
            int count = windows.Count;
            if (count == 0) return;

            double scaling = screen.Scaling;
            var wb = screen.WorkingArea;
            Rect screenRect = new(
                wb.X / scaling, wb.Y / scaling,
                wb.Width / scaling, wb.Height / scaling);

            const double WindowGap = 16.0;
            const double VerticalGap = 48.0;
            const double MinWidth = 280.0;
            const double MinHeight = 200.0;

            // --- 1. Compute AvailableRect by subtracting the dashboard area ---
            Rect availableRect = screenRect;

            if (dashboardWindow != null)
            {
                Rect dashRect = new(
                    dashboardWindow.Position.X / scaling,
                    dashboardWindow.Position.Y / scaling,
                    dashboardWindow.Bounds.Width,
                    dashboardWindow.Bounds.Height);

                if (dashRect.Intersects(screenRect))
                {
                    if (dashRect.Center.X < screenRect.Center.X)
                    {
                        // Dashboard on the left: use the right side
                        double newX = dashRect.Right + WindowGap;
                        availableRect = new Rect(newX, screenRect.Y,
                            screenRect.Right - newX, screenRect.Height);
                    }
                    else
                    {
                        // Dashboard on the right: use the left side
                        double newW = dashRect.Left - screenRect.X - WindowGap;
                        availableRect = new Rect(screenRect.X, screenRect.Y,
                            newW, screenRect.Height);
                    }

                    // Fallback: if the remaining area is too narrow, ignore avoidance
                    if (availableRect.Width < MinWidth || availableRect.Height < MinHeight)
                        availableRect = screenRect;
                }
            }

            // --- 2. Capture aspect ratios before touching WindowState ---
            const double FallbackAspect = 4.0 / 3.0;
            double[] aspects = new double[count];
            for (int i = 0; i < count; i++)
            {
                double w = windows[i].Bounds.Width;
                double h = windows[i].Bounds.Height;
                aspects[i] = (windows[i].WindowState == WindowState.Normal && w > 10 && h > 10)
                    ? w / h : FallbackAspect;
            }

            // --- 3. Restore all windows to Normal ---
            foreach (var win in windows)
            {
                if (win.WindowState != WindowState.Normal)
                    win.WindowState = WindowState.Normal;
            }

            // --- 4. Proportional row-packing (Mission Control style) ---
            int cols = (int)Math.Ceiling(Math.Sqrt(count));
            int rows = (int)Math.Ceiling((double)count / cols);

            double rowH = (availableRect.Height - VerticalGap * (rows + 1)) / rows;
            double currentY = availableRect.Y + VerticalGap;

            for (int r = 0; r < rows; r++)
            {
                int startIdx = r * cols;
                int rowCount = Math.Min(cols, count - startIdx);
                double aspectSum = 0;
                for (int j = 0; j < rowCount; j++) aspectSum += aspects[startIdx + j];

                double maxTotalW = availableRect.Width - WindowGap * (rowCount + 1);
                double scaledRowH = aspectSum > 0 && aspectSum * rowH > maxTotalW
                    ? maxTotalW / aspectSum
                    : rowH;
                scaledRowH = Math.Max(scaledRowH, MinHeight);

                double currentX = availableRect.X + WindowGap;
                for (int j = 0; j < rowCount; j++)
                {
                    int idx = startIdx + j;
                    var win = windows[idx];
                    double winW = Math.Max(aspects[idx] * scaledRowH, MinWidth);

                    win.Width = winW;
                    win.Height = scaledRowH;
                    win.Position = new PixelPoint(
                        (int)(currentX * scaling),
                        (int)(currentY * scaling));
                    currentX += winW + WindowGap;
                    win.Activate();
                }
                currentY += scaledRowH + VerticalGap;
            }
        }

        [RelayCommand]
        private async Task CloseSelectedWindows()
        {
            /*
            var selected = ManagedWindows.Where(m => m.IsSelected).ToList();
            foreach (var item in selected)
                item.Window.Close();
            */
            // OnManagedWindowClosed handles removal from the collection
            var selected = ManagedWindows
        .Where(m => m.IsSelected)
        .ToList();

            // 未保存チェック
            var unsaved = selected
                .OfType<MatrixPlotterListItemViewModel>()
                .Where(vm => vm.HasUnsavedChanges)
                .ToList();

            if (unsaved.Count > 0)
            {
                var titles = unsaved
                    .Select(vm => vm.FileName)
                    .ToList();

                // Use UnsavedChangesConfirmDialog
                bool discard = await UnsavedChangesConfirmDialog.ShowAsync(
                    DashboardWindow!,
                    titles, "Close Anyway");

                if (!discard)
                    return; // Cancel → 何もしない

                // Don't Save → 個別ダイアログを抑制してから Close
                foreach (var item in selected)
                    if (item.Window is MatrixPlotter p)
                        p.SuppressCloseConfirmation = true;
            }

            foreach (var item in selected)
                item.Window.Close();
        }

        /// <summary>
        /// Called from code-behind after ListBox selection changes.
        /// Updates <see cref="HasSelection"/> for action bar binding.
        /// </summary>
        internal void RefreshSelectionState()
        {
            var count = ManagedWindows.Count(m => m.IsSelected);
            HasSelection = count > 0;
            HasMultiSelection = count >= 2;
            HasVisibleMultiSelection = ManagedWindows.Count(m => m.IsSelected && m.IsWindowVisible) >= 2;
            HasExportableSelection = ManagedWindows.Any(m => m.IsSelected && m is IExportableAsImage);
        }
    }
}
