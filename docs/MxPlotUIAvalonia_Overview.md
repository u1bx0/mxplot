# MxPlot.UI.Avalonia — Overview

**Created**: 2026-04-22  
**Updated**: 2026-10-26  
**Japanese**: [MxPlotUIAvalonia_Overview_ja.md](./MxPlotUIAvalonia_Overview_ja.md)  
**Target**: `MxPlot.UI.Avalonia` (Avalonia 11.3.x), .NET 8 / .NET 10

---

## What Is MxPlot.UI.Avalonia?

`MxPlot.UI.Avalonia` is the cross-platform UI layer that brings `MxPlot.Core` data to the screen.  
It depends on `MxPlot.Core` as its model/backbone and provides:

- A standalone window (`MatrixPlotter`) for displaying `IMatrixData`
- An embeddable rendering control (`MxView`) with LUT, zoom, pan, and overlay support
- An orthogonal (XYZ slice) view panel (`OrthogonalPanel`)
- A profile plotter window (`ProfilePlotter`) for line-profile analysis
- A plugin/tool model for extending the UI without modifying the core

The library targets Avalonia 11 and runs on Windows, macOS, and Linux.

---

## Key Components

### `MatrixPlotter` (`Views/MatrixPlotter.cs`)

A full-featured `Window` subclass. One window per `IMatrixData`.

| Responsibility | Detail |
|---|---|
| Bitmap rendering | Delegates to `MxView` (LUT + WriteableBitmap) |
| Frame navigation | `AxisTracker` controls for each `Axis` |
| Value range control | `ValueRangeBar` + inline settings panel (Auto / Fixed / All / ROI modes) |
| Overlays | Rectangles, lines, ROI — drawn on Skia surface via `OverlayManager` |
| Orthogonal views | Bottom (XZ) and Right (YZ) slices via `OrthogonalPanel` |
| Status bar | Data type, memory size, zoom %, progress, notice/toast |
| Linked plotters | `LinkRefresh` for synchronized multi-window display |
| Composite mode | Multi-channel color compositing — see [Composite Rendering Guide](./MatrixPlotter_Composite_Guide.md) |
| ColorCoded projection | Depth-coded XY (Z-axis) projection, on its own child window — see [below](#colorcoded-depth-coded-projection) |
| External control | Facade properties (`Lut`, `IsInvertedColor`, `LutDepth`, `RangeMode`, `IsFixedRange`, `FixedRange`) — see [Usage Guide](./MatrixPlotter_Usage_Guide.md) |
| Interactive tools | `IPlotterTool` / `IMatrixPlotterContext` for tool extensions |

**Factory method:**

```csharp
MatrixPlotter.Create(data, lut: ColorThemes.Jet, title: "My Data").Show();
```

### `MxView` (`Controls/MxView.axaml.cs`)

The core rendering control. Converts `IMatrixData` frames to ARGB bitmaps via `LutBitmapWriter`
and a `LookupTable`, or via `CompositeBitmapWriter` when `RenderingMode.Composite` is active.

Key properties:
- `MatrixData` — the data source
- `FrameIndex` — currently displayed frame
- `Lut` — active `LookupTable`
- `IsFixedRange` / `FixedMin` / `FixedMax` — range override
- `IsInvertedColor` / `LutDepth` — LUT inversion and quantization level
- `RenderingMode` — `Lut` (default), `Composite`, or `ColorCoded` (see [ColorCoded](#colorcoded-depth-coded-projection) below)
- `CompositeRecipes` / `CompositeBlendMode` / `CompositeFrameIndices` — multi-channel composite state
- `Zoom`, `IsFitToView` — display transform
- `OverlayManager` — manages overlay objects

Key events:
- `MatrixDataChanged` — fired when `MatrixData` is replaced
- `RenderingPropertyChanged` — fired when any of the rendering properties above changes.
  This is what lets a direct `MainView.Lut = …` assignment propagate back up to `MatrixPlotter`
  and its ViewModel (see the [Usage Guide](./MatrixPlotter_Usage_Guide.md))
- `AutoRangeComputed` — fired with frame min/max after Auto render
- `ScrollStateChanged` — zoom/pan changes

> `MxView.BitmapRefreshed` is `internal` and cannot be subscribed to from outside the assembly.
> Use `MatrixPlotter.ViewUpdated`, which forwards the same signal.

### `OrthogonalPanel` and `OrthogonalViewController`

`OrthogonalPanel` is a grid layout containing three `MxView` instances:
- `MainView` — XY plane (primary)
- `BottomView` — XZ plane (X shared with `MainView`, Z along the vertical screen direction)
- `RightView` — YZ plane (Y shared with `MainView`, Z along the horizontal screen direction)

`OrthogonalViewController` wires the three views together:
- Synchronizes `FrameIndex` and render settings across all views
- Manages the XY-projection window (Z-axis depth display)

Orthogonal mode is activated automatically when `MatrixData` has 3+ axes.

### ColorCoded (depth-coded projection)

`RenderingMode.ColorCoded` is not an independent feature or a mode a user "enters" on an
arbitrary window the way Composite is — it's **one form of the XY (Z-axis) projection**: the same
winner-value scan as a Max/Min projection (`ExtremumIndexOperation`), plus the winner's *source
Z-index* colorized through a depth palette. Because of that:

- It only ever appears on the **ephemeral XY-projection child window** created by
  `MatrixPlotter.VolumeOperation.cs`'s `OnXYProjectionChanged` — never as something set directly
  on an ordinary window's `MxView`. `ProjectionSelector` offers it only on the X-Y (Z Projection)
  row, as four extra picks (Color(RGB-Max)/Color(RGB-Add)/Color(Max)/Color(Min)) layered on top of the plain projection modes;
  `MxPlot.Core`'s own `ProjectionMode` enum is untouched — the distinction is reported separately
  via `ProjectionSelector.IsColorCoded(plane)`.
- The picks differ in how depth becomes color. `Color(Max)`/`Color(Min)` take the depth color of the single brightest/darkest slice per pixel, so the color reads directly as depth. `Color(RGB-Max)` tints every slice by its depth and keeps the largest R, G and B component separately; `Color(RGB-Add)` sums the tinted slices (clamped at 255) and whites out on dense stacks. Both RGB picks let structures at different depths overlap and mix, so colors outside the palette can appear.
- The child window's own live `MatrixData` stays an ordinary winner-*value* projection result
  (same type as the source) — Duplicate/Convert/Filter/Save all work on it like any other
  projection. Only the **display** is special: `ColorCodedBitmapWriter` combines that data with a
  winner-index/depth-palette/range/invert bundle (`ColorCodedRenderInfo`), scanned and owned by
  the *parent*'s `OrthogonalViewController`. `Color(RGB-Max)`/`Color(RGB-Add)` blend every slice of the swept range instead (`ColorCodedRgbBlender`, on a background thread, again owned by the parent) and hand the result over as `ColorCodedRenderInfo.BlendedArgb`, which the writer just copies to the bitmap.
- It does have a **dedicated UI component**: `MatrixPlotter.ColorCoded.cs` reuses the ordinary LUT
  header's `LutSelector`/`ValueRangeBar` controls as-is, but swaps in its own details panel —
  Start/End (scan range) + Invert — replacing the normal Level/Histogram panel, which has no
  meaning for a depth-coded projection.
- Composite and ColorCoded are mutually exclusive (both are defined in terms of a
  depth/Z-like axis).
- Unlike the live child window, **baking** a ColorCoded projection (via the ordinary Create
  Projection dialog) does *not* keep the winner-value data — it decomposes the already-colorized
  ARGB result into a genuine 3-channel **RGB `MatrixData<byte>`** (`ColorAxis.CreateRgb()`), the
  same shape as any other RGB dataset. The bake carries its Start/End/LUT/Invert (and the
  ValueMin/Max actually applied) into the operation's history entry for reproducibility.

### `ProfilePlotter`

A secondary window opened from `MatrixPlotter` for line-profile analysis.  
Displays pixel value along a `LineObject` overlay as a 1D chart.  
Multiple profiles can be open simultaneously and are automatically closed when the parent `MatrixPlotter` closes.

### `MxPlotHostApplication` (`MxPlotHost.cs`)

A minimal `Avalonia.Application` subclass for hosting MxPlot windows inside a non-Avalonia
application (WinForms, WPF, console). It loads the Fluent theme and the MxPlot styles and creates
no main window, so the host project does not need an `Application` subclass of its own.

```csharp
// Call once at application startup, before any MatrixPlotter.Create()
AppBuilder.Configure<MxPlotHostApplication>()
    .UseWin32()
    .UseSkia()
    .SetupWithoutStarting();
```

> There is no static `MxPlotHost.Initialize()` helper. The host picks its own platform backend
> through `AppBuilder`, as above.

See [WinForms / WPF Integration Guide](./MatrixPlotter_NonAvalonia_Integration_Guide.md) for details,
and [MatrixPlotter Basic Usage Guide](./MatrixPlotter_Usage_Guide.md) for the console variant,
which additionally needs `Dispatcher.UIThread.MainLoop`.

### `MxPlotScriptHost` (`MxPlotScriptHost.cs`)

Where `MxPlotHostApplication` assumes the host already runs a message loop, `MxPlotScriptHost` is
for hosts that have none — .NET 10 file-based apps (`dotnet run app.cs`), console tools, notebook
cells. `Run(script, configure?)` starts the Avalonia message loop, runs `script` off the UI thread,
and returns once every window the script opened has closed; `Start` offers a non-blocking variant
for REPL/notebook use (`PlatformNotSupportedException` on macOS, where AppKit requires the loop on
the process main thread). One `Run`/`Start` per process — Avalonia can only be initialized once.

```csharp
MxPlotScriptHost.Run(() =>
{
    var plotter = MxPlotScriptHost.Show(data, title: "My Data");
});
```

See [MatrixPlotter Basic Usage Guide § Scripting with MxPlotScriptHost](./MatrixPlotter_Usage_Guide.md#scripting-with-mxplotscripthost)
for the full API and the thread-affinity contract shared with `MxPlotHostApplication`.

---

## Plugin / Tool Model

There are four distinct extension points, for four different jobs:

| Interface | Job | Menu location |
|---|---|---|
| `IPlotterTool` | Interactive on-canvas tool (crop, measure, annotate) that stays active on its window until it completes or is cancelled | Processing menu (e.g. Crop) |
| `IMatrixPlotterPlugin` | Own processing of the data the window holds, through a context | "Plugins" tab |
| `IMatrixPlotterFeature` | Enhancement that starts from the window, including UI (e.g. another viewer) | Data tab, View group |
| `IRenderExportPlugin` | Export the rendered view (not raw data) to a file | "Export as…" submenu |

### `IPlotterTool`

Implement `IPlotterTool` to create interactive tools (crop, measure, annotate, etc.).

```csharp
public interface IPlotterTool : IDisposable
{
    event EventHandler<IMatrixData?>? Completed;
    event EventHandler? Cancelled;

    void Invoke(PlotterToolContext context);
    void NotifyContextChanged(PlotterToolContext newContext) { }  // default: no-op
}
```

The active tool is managed by `MatrixPlotter` internally. Only one tool can be active at a time.
`Invoke` starts the tool and receives a `PlotterToolContext` (`MainView`, `HostVisual`, `Data`,
`OrthoPanel`, `DepthAxisName`); when `Completed` fires, its `IMatrixData?` argument — the tool
result, or `null` if no data change occurred — is applied (e.g., cropped data replaces the current
dataset). `NotifyContextChanged` lets a running tool re-validate itself when the host context
changes underneath it (e.g., the depth axis is switched, or the data is replaced).

### `IMatrixPlotterContext`

Passed to plugin code to give controlled access to the host plotter:

```csharp
public interface IMatrixPlotterContext
{
    IMatrixData Data { get; }
    double DisplayMinValue { get; set; }   // setting this also switches to fixed-range mode
    double DisplayMaxValue { get; set; }   // setting this also switches to fixed-range mode
    TopLevel? Owner { get; }
    string Title { get; }                  // title of the host window
    IPlotWindowService WindowService { get; }
    IDisposable ShowLiveMatrixPlotter(IMatrixData initial, string title,
        Func<PlotLiveInput, CancellationToken, IMatrixData?> transform);
    int ActiveFrameIndex { get; }
    LookupTable? CurrentLut { get; }
    bool IsLutInverted { get; }

    WriteableBitmap RenderFrame(int frameIndex,
                                 double valueMin = double.NaN,
                                 double valueMax = double.NaN);
}
```

`RenderFrame` is the primary building block for frame-export plugins: it renders any frame with
the plotter's current (or an overridden) LUT and value range, returning a caller-owned
`WriteableBitmap` at the data's native resolution. Looping it over every frame index produces the
sequence needed for video/GIF export.

`ShowLiveMatrixPlotter` opens a window that follows the host: it first shows `initial`, and is then
recomputed by `transform` (on a background thread, with a cancellation token) whenever the host's active
frame changes or its data is refreshed. The window closes together with the host, and disposing the returned
handle closes it earlier. `PlotLiveInput` carries the displayed `Frame` and the host's complete `Source`;
both are read-only. Call it on the UI thread.

### `IMatrixPlotterPlugin`

Implement `IMatrixPlotterPlugin` to add a one-shot command to the "Plugins" menu tab:

```csharp
public interface IMatrixPlotterPlugin
{
    string CommandName { get; }             // menu label
    string Description { get; }             // tooltip
    string? GroupName => null;              // optional sub-header grouping
    void Run(IMatrixPlotterContext context); // runs on the UI thread
}
```

### `IRenderExportPlugin`

Implement `IRenderExportPlugin` to add an entry to every window's "Export as…" submenu. Unlike
`IMatrixDataWriter` (registered via `FormatRegistry` for raw pixel data), this exports the
*rendered* view — LUT and overlays already applied — as BGRA32 frames via `IRenderHost.RenderFrameAsync`.
Used by `MxPlot.UI.Avalonia.Video` for AVI/MP4 export; see the interface's own XML doc for the
full `ExportAsync` contract (progress reporting, cancellation, `RequiresStack`).

### `IMatrixPlotterFeature`

Implement `IMatrixPlotterFeature` to enhance the window itself, for example with another kind of viewer. The
feature receives the `MatrixPlotter` and is registered in `MatrixPlotterFeatureRegistry`. See the
[Extension Development Guide](./MxPlot_Extensions_Guide.md#5-matrixplotter-feature-imatrixplotterfeature).

### `MatrixPlotterPluginRegistry`

Central static registry for all three kinds of plugin (`Plugins`, `ExportPlugins` — `IPlotterTool`
instances are per-invocation, not registered here). Plugins can be added programmatically via
`AddPlugin`/`AddExportPlugin` or discovered from a directory of DLLs via `LoadFromDirectory`.
`PluginsChanged`/`ExportPluginsChanged` fire on the UI thread so `MatrixPlotter` can rebuild its
menus when the list changes. Also provides the `IPlotWindowService` used by `IMatrixPlotterContext`.

---

## Dependency Overview

```
MxPlot.UI.Avalonia
    ├── MxPlot.Core          (IMatrixData, MatrixData<T>, Axis, ...)
    ├── MxPlot.Extensions.Fft (Processing > FFT; brings Math.NET Numerics)
    └── Avalonia 11          (Window, Controls, Skia rendering)
```

`MxPlot.Core` has no dependency on Avalonia and can be used independently in headless/server scenarios.

---

## Custom Lookup Tables (LUTs)

`MatrixPlotter` maps data values to colors with a `LookupTable` (namespace `MxPlot.UI.Avalonia.Rendering`). The built-in themes are properties of the static `ColorThemes` class (Grayscale, Hot, OrangeHot, GreenHot, Cold, Profiler, Spectrum, Jet, Turbo, Viridis, CoolWarm, Phase, HiLo). Every theme, built-in or custom, is also registered under its name (`ColorThemes.Get(name)`, `ColorThemes.Names`), and that registry is what the LUT selector lists. Custom LUTs can be added in two ways:

### Method 1: External `.mlut` Files (Automatic Loading)

Place `.mlut` files in the `LUTs/` folder of an add-on root. The roots are the same ones used for plugins and file-format extensions (see `AddOnFolders` and [Extensions Guide § Deployment Summary](./MxPlot_Extensions_Guide.md#9-deployment-summary)):

| Root | Where |
|---|---|
| The application folder | Next to `MxPlot.App.exe` (on macOS, `Contents/MacOS` inside the bundle) |
| The per-user folder | macOS only: `~/Library/Application Support/MxPlot`, the recommended place on macOS |
| The folder that holds `MxPlot.app` | macOS only, not recommended |
| The working directory | Searched as well, so a script can keep its own `LUTs/` folder |

How the files are picked up:

- `LutSelector` scans these folders **once**, the first time a selector is created in the process. A file added while the application is running is not seen until the next start.
- Subfolders are scanned too. The `LUTs` folder name and the `.mlut` extension are matched case-insensitively on every platform.
- A file that cannot be parsed is skipped; the other files still load.
- A LUT whose name matches one that is already registered replaces it, built-in themes included.
- Only `LutSelector` triggers the scan. Code that uses `ColorThemes` without any selector (for example a headless tool) must call `ColorThemes.LoadFromDirectory(...)` itself.

**File format:**

```
<LUT Name>
<Levels>[, <MissingColorHex>]
<R>, <G>, <B>
<R>, <G>, <B>
...
```

- **Line 1**: LUT name (displayed in the selector)
- **Line 2**: Number of color levels, optionally followed by the missing-value color as hexadecimal `RRGGBB` (e.g., `5, 0000FF` for blue)
- **Lines 3+**: one color per line, as an RGB triplet (0-255) or as a hex value in `RRGGBB` order (e.g., `FF8800`).
- Empty lines and lines starting with `#` are ignored

The file is not interpolated when it is read: if fewer color lines than `Levels` are provided, the last color is repeated for the remaining levels, and extra lines are ignored. Interpolation happens at display time instead. The LUT is resampled to the plotter's Level setting (`LutDepth`, 256 by default) by linear interpolation in RGB, so a short file is enough to describe a gradient. For example, this five-level file (`CustomHot.mlut`) is shown as a smooth gradient at the default Level, and as five flat bands if the Level is lowered to 5:

```
CustomHot
5, 0000FF
0, 0, 0
128, 0, 0
255, 128, 0
255, 255, 128
255, 255, 255
```

### Method 2: Programmatic Registration

Load and register a LUT at runtime:

```csharp
using MxPlot.UI.Avalonia.Rendering;

// From file
var lut = ColorThemes.LoadFromFile("path/to/custom.mlut");
if (lut != null)
    ColorThemes.Register(lut);

// From a folder (recursive by default); returns how many LUTs were registered
int count = ColorThemes.LoadFromDirectory("path/to/luts");

// Or create manually: the constructor takes colors packed as R | (G << 8) | (B << 16),
// so 0xFF0000 is blue here (unlike the RRGGBB text in a .mlut file)
int[] colors = new int[256];
for (int i = 0; i < 256; i++)
{
    int r = i;
    int g = i / 2;
    int b = 255 - i;
    colors[i] = r | (g << 8) | (b << 16);
}
var customLut = new LookupTable("MyCustomLUT", colors, missingColor: 0xFF00FF);
ColorThemes.Register(customLut);
```

`LoadFromFile` returns `null` for a file whose header cannot be parsed, and throws `ArgumentException` for a file with fewer than three lines (name, header, at least one color). A registered LUT can be assigned with `plotter.Lut = customLut`, or looked up by name with `ColorThemes.Get("MyCustomLUT")`.

---

## Related Documents

- [MatrixPlotter Basic Usage Guide](./MatrixPlotter_Usage_Guide.md) (includes [Scripting with MxPlotScriptHost](./MatrixPlotter_Usage_Guide.md#scripting-with-mxplotscripthost))
- [MatrixPlotter Composite Rendering Guide](./MatrixPlotter_Composite_Guide.md)
- [WinForms / WPF Integration Guide](./MatrixPlotter_NonAvalonia_Integration_Guide.md)
- [MatrixPlotter Metadata Format Guide](./MatrixPlotter_MetadataFormat_Guide.md)
- [MxPlot Extensions Guide](./MxPlot_Extensions_Guide.md)
