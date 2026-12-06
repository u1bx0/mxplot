using Avalonia.Threading;
using MxPlot.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MxPlot.UI.Avalonia.Views
{
    public partial class MatrixPlotter
    {
        // ── Live derived views ────────────────────────────────────────────────
        //
        // One source window, N follower windows, each showing a transform of whatever the source
        // currently displays. Spatial Filter results, Log Transform results and the orthogonal live
        // extracts are all the same shape: subscribe to the source, recompute on every change with
        // the previous computation cancelled, push the result into the follower, and tear
        // everything down when either window closes. FollowerLink owns that shape; callers supply
        // only the transform.
        //
        // Not to be confused with MatrixPlotterSyncGroup, which broadcasts display settings between
        // peers with no source/follower hierarchy, or with CropTool's leader/follower ROI sync.

        /// <summary>How a recomputed result is pushed into the follower window.</summary>
        internal enum FollowerCommit
        {
            /// <summary>
            /// Swaps in the new data via <see cref="UpdateProjectionData"/>.
            /// </summary>
            /// <remarks>
            /// Deliberately not a full <see cref="SetMatrixData"/> re-initialization. The window was
            /// already set up when it was created, and its shape does not change from one update to
            /// the next, so re-initializing buys nothing and costs plenty: it rebuilds the chrome,
            /// resets overlay state the user may be measuring with, and tears Composite mode down
            /// so it has to be entered again - rebuilding those panels and dropping any flyout the
            /// user has open, several times a second under a live feed.
            /// </remarks>
            UpdateView,

            /// <summary>
            /// The recompute wrote into the follower's existing frame buffers, so there is nothing
            /// to swap - just redraw. Keeps one <see cref="IMatrixData"/> instance on screen for the
            /// window's whole life, which allocates nothing per update and leaves subscriptions to
            /// that instance valid. The recompute owns invalidating the min/max cache it dirtied.
            /// </summary>
            RefreshInPlace,
        }

        /// <summary>The outcome of one recompute.</summary>
        /// <param name="Data">The data to display in the follower window.</param>
        /// <param name="CompositeChannelAxisName">
        /// Non-<c>null</c> when <paramref name="Data"/> is a Composite channel cube, naming the
        /// axis to re-enter Composite mode on after the commit. <c>null</c> for ordinary data.
        /// </param>
        internal readonly record struct FollowerUpdate(
            IMatrixData Data,
            string? CompositeChannelAxisName = null);

        /// <summary>
        /// Recomputes the follower's content from the current state of <paramref name="source"/>.
        /// Return <c>null</c> to skip this tick.
        /// </summary>
        /// <remarks>
        /// The source is passed as a whole plotter rather than as an <see cref="IMatrixData"/>
        /// because the transform usually needs more than the data: Composite-aware callers ask it
        /// for the current channel cube, and the orthogonal extracts read the slice position off it.
        /// </remarks>
        internal delegate Task<FollowerUpdate?> FollowerRecompute(
            MatrixPlotter source, CancellationToken cancellationToken);

        /// <summary>
        /// Keeps a follower window recomputed from a source window, and tears the link down when
        /// either closes.
        /// </summary>
        internal sealed class FollowerLink : IDisposable
        {
            private readonly MatrixPlotter _follower;
            private readonly MatrixPlotter _source;
            private readonly FollowerRecompute _recompute;
            private readonly FollowerCommit _commit;

            private readonly EventHandler _refreshedHandler;
            private readonly EventHandler? _activeIndexHandler;
            private readonly EventHandler<IMatrixData?>? _activeIndexDataHandler;
            private readonly EventHandler<IMatrixData?>? _dataReplacedHandler;
            private readonly EventHandler _valueModeHandler;

            // The data instance whose ActiveIndexChanged is subscribed to. The frame is a property of
            // the instance, so the subscription moves to each new instance the source is given, and
            // teardown unsubscribes from this one rather than from source.MatrixData.
            private IMatrixData? _subscribedData;

            private CancellationTokenSource? _cts;
            private bool _inFlight;
            private bool _disposed;

            /// <summary>How a recomputed result is pushed into the follower.</summary>
            internal FollowerCommit Commit => _commit;

            /// <summary>The settings of the recompute the user can edit, or <c>null</c> when it has none.</summary>
            internal IFollowerProperties? Properties { get; }

            /// <param name="follower">The window being kept up to date.</param>
            /// <param name="source">The window driving it.</param>
            /// <param name="recompute">Produces the follower's new content.</param>
            /// <param name="commit">How the result is applied; see <see cref="FollowerCommit"/>.</param>
            /// <param name="trackActiveIndex">
            /// Whether frame-slider navigation on the source should trigger a recompute. Pass
            /// <c>false</c> for transforms pinned to a captured position, which only care about
            /// content changes.
            /// </param>
            /// <param name="closeOnSourceDataReplaced">
            /// Whether the follower should close when the source swaps its <see cref="IMatrixData"/>
            /// instance. Pass <c>true</c> when the transform closed over a specific instance: it
            /// would otherwise keep recomputing from data the source has already let go of.
            /// Transforms that re-read <see cref="MatrixData"/> on every tick do not need this -
            /// they simply follow the new instance.
            /// </param>
            /// <param name="properties">
            /// The settings of <paramref name="recompute"/> the user can edit from the follower, or
            /// <c>null</c> when there are none. See <see cref="EditLiveUpdateSettingsAsync"/>.
            /// </param>
            internal FollowerLink(
                MatrixPlotter follower,
                MatrixPlotter source,
                FollowerRecompute recompute,
                FollowerCommit commit = FollowerCommit.UpdateView,
                bool trackActiveIndex = true,
                bool closeOnSourceDataReplaced = false,
                IFollowerProperties? properties = null)
            {
                _follower = follower ?? throw new ArgumentNullException(nameof(follower));
                _source = source ?? throw new ArgumentNullException(nameof(source));
                _recompute = recompute ?? throw new ArgumentNullException(nameof(recompute));
                _commit = commit;

                source._followers.Add(follower);
                Properties = properties;
                follower._followerLink = this;
                follower.UpdateFreezeButtonVisibility();
                // The follower's menu offers the settings; it may have been built before this link existed.
                if (properties != null) follower.InvalidateMenuPanel();

                _refreshedHandler = (_, _) => Fire();
                source.Refreshed += _refreshedHandler;

                if (trackActiveIndex)
                {
                    _activeIndexHandler = (_, _) => Fire();
                    SubscribeActiveIndex(source.MatrixData);
                    _activeIndexDataHandler = (_, data) => SubscribeActiveIndex(data);
                    source.MatrixDataChanged += _activeIndexDataHandler;
                }

                if (closeOnSourceDataReplaced)
                {
                    _dataReplacedHandler = (_, _) => _follower.Close();
                    source.MatrixDataChanged += _dataReplacedHandler;
                }

                // A follower that reduced a multi-mode source to single values read them in the source's
                // value mode, so it is recomputed when that mode changes. A follower that kept the element
                // type (Transpose, ROI, ...) does not depend on the mode.
                _valueModeHandler = (_, _) =>
                {
                    if (_source.MatrixData?.ElementType.ValueModeCount > 1
                        && _follower.MatrixData?.ElementType.ValueModeCount == 1)
                        Fire();
                };
                source.ComplexValueModeChanged += _valueModeHandler;

                source.Closed += OnSourceClosed;
                follower.Closed += OnFollowerClosed;
            }

            /// <summary>
            /// Starts a recompute, cancelling any still in flight so only the latest result lands.
            /// </summary>
            /// <remarks>
            /// Fire-and-forget on purpose. <see cref="Refreshed"/> is raised inside the source's
            /// <c>_isRefreshing</c> guard, so a handler that recomputed synchronously and pushed
            /// back into the plotter would be swallowed by it.
            /// <para>
            /// <see cref="IMatrixData.ActiveIndexChanged"/> is raised straight from the property
            /// setter with no marshalling, so a background write would otherwise reach the UI here.
            /// </para>
            /// </remarks>
            /// <summary>
            /// Requests a recompute from outside the usual triggers (source Refreshed/ActiveIndexChanged),
            /// e.g. an overlay's own geometry changing. Same coalescing/cancellation behavior as those.
            /// </summary>
            internal void RequestRecompute() => Fire();

            private void Fire()
            {
                if (_disposed) return;

                if (!Dispatcher.UIThread.CheckAccess())
                {
                    Dispatcher.UIThread.Post(Fire);
                    return;
                }

                if (_commit == FollowerCommit.RefreshInPlace)
                {
                    // In-place writes share one destination, so cancelling and starting over would
                    // let two recomputes interleave rows into the buffer being displayed. Coalesce
                    // instead: drop this tick, and the next one after the current write finishes
                    // picks up whatever the source looks like by then.
                    if (_inFlight) return;
                    _inFlight = true;
                    _cts?.Dispose();
                    _cts = new CancellationTokenSource();
                    _ = FireAsync(_cts.Token);
                    return;
                }

                _cts?.Cancel();
                _cts?.Dispose();
                _cts = new CancellationTokenSource();
                _ = FireAsync(_cts.Token);
            }

            private async Task FireAsync(CancellationToken ct)
            {
                FollowerUpdate? update;
                try
                {
                    update = await _recompute(_source, ct);
                }
                catch (OperationCanceledException) { return; }
                catch { return; }
                finally { _inFlight = false; }

                if (_disposed || ct.IsCancellationRequested || update == null) return;

                _follower.CommitLinkedUpdate(update.Value, _commit);
            }

            private void SubscribeActiveIndex(IMatrixData? data)
            {
                if (_activeIndexHandler == null) return;
                if (_subscribedData != null) _subscribedData.ActiveIndexChanged -= _activeIndexHandler;
                _subscribedData = data;
                if (data != null) data.ActiveIndexChanged += _activeIndexHandler;
            }

            private void OnSourceClosed(object? sender, EventArgs e) => _follower.Close();

            private void OnFollowerClosed(object? sender, EventArgs e) => Dispose();

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;

                _cts?.Cancel();
                _cts?.Dispose();
                _cts = null;

                _source.Refreshed -= _refreshedHandler;
                _source.ComplexValueModeChanged -= _valueModeHandler;
                if (_activeIndexDataHandler != null)
                    _source.MatrixDataChanged -= _activeIndexDataHandler;
                SubscribeActiveIndex(null);
                if (_dataReplacedHandler != null)
                    _source.MatrixDataChanged -= _dataReplacedHandler;

                _source.Closed -= OnSourceClosed;
                _follower.Closed -= OnFollowerClosed;
                _source._followers.Remove(_follower);

                if (ReferenceEquals(_follower._followerLink, this))
                    _follower._followerLink = null;
            }
        }

        // ── Follower / source bookkeeping ─────────────────────────────────────

        /// <summary>The link keeping this window up to date, when it is a follower.</summary>
        private FollowerLink? _followerLink;

        /// <summary>
        /// Windows currently recomputed from this one. Tracked so that replacing this window's own
        /// data in place can close them: they would otherwise keep tracking a
        /// <see cref="IMatrixData"/> instance this window has already discarded.
        /// </summary>
        private readonly List<MatrixPlotter> _followers = [];

        /// <summary>
        /// Whether this window's content is being driven by a <see cref="FollowerLink"/>.
        /// Automatic, not overridable from outside: it reflects MxPlot's own Sync feature
        /// (Log Transform and Spatial Filter results, orthogonal live extracts) invariant, so a host
        /// cannot accidentally re-enable "Replace data" on a genuine follower. Hosts that want
        /// the same protection for their own externally-driven windows should use
        /// <see cref="AllowDataReplace"/> instead; see <see cref="IsReplaceDataBlocked"/>, which
        /// combines both.
        /// </summary>
        internal bool IsFollower => _followerLink != null;

        /// <summary>
        /// Whether this window's data is replaced by a new <see cref="IMatrixData"/> instance on every
        /// update: a <see cref="FollowerLink"/> follower committed with
        /// <see cref="FollowerCommit.UpdateView"/> (Live update results, ROI Views). A follower that is
        /// refreshed in place keeps its one instance.
        /// </summary>
        private bool ReceivesNewDataInstances => _followerLink?.Commit == FollowerCommit.UpdateView;

        /// <summary>
        /// Shows the axis trackers' Freeze buttons (which open the orthogonal side views and the
        /// XY-projection window) only while this window is not <see cref="ReceivesNewDataInstances"/>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The orthogonal controller keeps the instance it was activated with, but such a window gets
        /// a new instance on every update (<see cref="UpdateProjectionData"/>). The controller would go
        /// on reading a stale instance whose dimensions have been released, so the side views and the
        /// projection would show outdated content or none at all. Re-targeting the controller on every
        /// swap is not supported, so the feature is not offered.
        /// </para>
        /// <para>
        /// This matters when such a window shows a Composite channel cube and is switched to LUT mode:
        /// the cube then looks like a stack with a Channel axis, which invites a Freeze. To browse it
        /// with orthogonal views, Duplicate the window: the copy is an ordinary window with its own data.
        /// </para>
        /// </remarks>
        private void UpdateFreezeButtonVisibility()
        {
            bool available = !ReceivesNewDataInstances;
            foreach (var tracker in _axisTrackers.Values)
                tracker.FreezeButton.IsVisible = available;
        }

        /// <summary>
        /// Whether Processing dialogs should disable their "Replace data" option for this window -
        /// either because it is a genuine <see cref="FollowerLink"/> follower (<see cref="IsFollower"/>),
        /// or because the host opted out via <see cref="AllowDataReplace"/>. This is what call sites
        /// pass as the dialogs' <c>isReplaceBlocked</c> parameter.
        /// </summary>
        internal bool IsReplaceDataBlocked => IsFollower || !AllowDataReplace;

        /// <summary>
        /// The menu text for editing what this window computes from its source, e.g. <c>Edit Formula…</c>,
        /// or <see langword="null"/> when the window is not a follower with editable settings.
        /// </summary>
        public string? LiveUpdateSettingsLabel => _followerLink?.Properties?.MenuLabel;

        /// <summary>
        /// Lets the user edit what this window computes from its source (see
        /// <see cref="LiveUpdateSettingsLabel"/>) in a modal dialog, and recomputes the window each time the
        /// settings are applied. Returns whether they were applied at least once; <see langword="false"/>
        /// when the window has no such settings. Must be called on the UI thread.
        /// </summary>
        public async Task<bool> EditLiveUpdateSettingsAsync()
        {
            var link = _followerLink;
            if (link?.Properties is not { } properties) return false;
            bool changed = false;
            await properties.EditAsync(this, () =>
            {
                changed = true;
                _refreshMetaTabOnLinkedUpdate = true;
                link.RequestRecompute();
            });
            return changed;
        }

        /// <summary>
        /// Set when the settings of this follower's link were edited: the next result carries a different
        /// history, so the Metadata tab is rebuilt once when that result arrives. Ordinary updates do not
        /// rebuild it - their metadata says the same, and a rebuild would reset the tab under the reader.
        /// </summary>
        private bool _refreshMetaTabOnLinkedUpdate;

        /// <summary>
        /// Closes every window recomputed from this one, cascading down any chain. Call wherever
        /// this window's own <see cref="_currentData"/> is replaced in place.
        /// </summary>
        internal void CloseFollowers()
        {
            // Snapshot: closing a follower disposes its FollowerLink, which mutates this list.
            foreach (var follower in _followers.ToList())
                follower.Close();
        }

        /// <summary>
        /// Applies a <see cref="FollowerLink"/> result, restoring Composite mode afterwards when the
        /// payload is a channel cube - both commit paths reset it in their own way.
        /// </summary>
        private void CommitLinkedUpdate(in FollowerUpdate update, FollowerCommit commit)
        {
            if (commit == FollowerCommit.RefreshInPlace)
            {
                // Nothing was swapped, so the ordinary redraw path is the whole commit: it renders
                // the rewritten buffers, updates the derived panels and raises Refreshed for
                // anything derived from this window in turn. The orthogonal slices and projection
                // are cut from those buffers too, so they are rebuilt with them.
                Refresh(rebuildOrthogonalData: true);
                return;
            }

            UpdateProjectionData(update.Data);
            if (update.CompositeChannelAxisName != null)
            {
                // In Composite the per-frame index refresh is all that is needed - the mode itself
                // is still standing, precisely because nothing re-initialized.
                RefreshCompositeAfterDataSwap();
            }
            else if (_isCompositeMode)
            {
                // The source stopped supplying a Channel-axis cube (typically because its own
                // Composite mode was just exited - see the equivalent transition in
                // ApplyCompositeStateToProjectionWindow), but this follower is still rendering as
                // Composite against data that no longer has the shape Composite assumes:
                // _view.CompositeFrameIndices stays sized for the old channel count while the new
                // data's frame count shrank. Left alone, that mismatch surfaces later as an
                // unrelated-looking ArgumentOutOfRangeException the moment anything reads a
                // per-channel pixel against it - e.g. the mouse-hover value overlay. Falling back
                // to LUT here keeps the follower's state consistent with what UpdateProjectionData
                // just swapped in.
                ExitCompositeMode();
            }
            else
            {
                SyncCurrentDataFromView();
            }

            if (_refreshMetaTabOnLinkedUpdate)
            {
                _refreshMetaTabOnLinkedUpdate = false;
                RefreshMetaTab();
            }
        }
    }
}
