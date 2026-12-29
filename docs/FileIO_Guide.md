# File I/O Guide

> Last Updated: 2026-12-28

How `MxPlot.Core` reads and writes files. The core defines the framework and three built-in formats; each `MxPlot.Extensions.*` package adds formats to the same framework.

## Design

A format is a class that implements one or both of these interfaces:

| Interface | Role |
|---|---|
| `IMatrixDataReader` | `Read(path)` returns `IMatrixData`; `Read<T>(path)` returns `MatrixData<T>` |
| `IMatrixDataWriter` | Writes a `MatrixData<T>` |

Both derive from `IFileFormatDescriptor` (format name, extensions, dialog filter).

What a format can do beyond that is expressed by capability interfaces. Test for them before use.

| Interface or member | Capability |
|---|---|
| `IProgressReportable` | Progress reporting |
| `IVirtualLoadable` | Choosing between in-memory and on-demand loading |
| `ICompressible` | Turning compression on or off when writing |
| `IMatrixDataReader.CancellationToken` | Canceling a read, where `IsCancellable` is `true` |

`FormatRegistry` holds the known formats and creates a new instance for each operation.

## Reading and Writing

When you know the format, create it yourself:

```csharp
var data = MatrixData<float>.Load("input.mxd", new MxBinaryFormat());
data.SaveAs("output.csv", new CsvFormat());
```

To choose by file extension, ask the registry:

```csharp
var reader = FormatRegistry.CreateReader(path)
    ?? throw new NotSupportedException($"No reader for {path}");
using IMatrixData data = reader.Read(path);   // the element type comes from the file

var writer = FormatRegistry.CreateWriter("copy.mxd");
if (writer != null) data.SaveAs("copy.mxd", writer);
```

`Read<T>` and `MatrixData<T>.Load` require `T` to suit the file; use `Read` when you do not know the type.

`FormatRegistry.ReaderDescriptors` / `WriterDescriptors`, `GetOpenDialogFilter()` and `GetSaveDialogFilter()` build file dialogs from the registered formats.

## Formats

| Format | Extensions | Package | Read | Write | On-demand loading |
|---|---|---|:---:|:---:|:---:|
| MxPlot Binary | `.mxd` | Core | ✓ | ✓ | ✓ (uncompressed) |
| CSV and text | `.csv` | Core | ✓ | ✓ | — |
| FITS | `.fits`, `.fit`, `.fts` | Core | ✓ | ✓ | — |
| OME-TIFF | `.ome.tif`, `.ome.tiff`, `.ome` | [Tiff](../MxPlot/MxPlot.Extensions.Tiff/README.md) | ✓ | ✓ | ✓ |
| TIFF (ImageJ-compatible) | `.tif`, `.tiff` | [Tiff](../MxPlot/MxPlot.Extensions.Tiff/README.md) | ✓ | ✓ | ✓ |
| HDF5 | `.h5`, `.hdf5` | [Hdf5](../MxPlot/MxPlot.Extensions.Hdf5/README.md) | — | ✓ | — |
| Images | `.png`, `.jpg`, `.jpeg`, `.bmp`, `.gif`, `.webp` | [Images](../MxPlot/MxPlot.Extensions.Images/README.md) | ✓ | — | — |

When several formats match a path, the longest extension wins (`.ome.tif` over `.tif`).

## Extension Formats

The registry loads every `MxPlot.Extensions.*.dll` in the application folder, so referencing the package is enough. For DLLs elsewhere or with other names:

```csharp
FormatRegistry.ScanAndRegister(directory, "MyCompany.*.dll");
FormatRegistry.Register<MyFormat>();   // or RegisterReader<T> / RegisterWriter<T>
```

To implement a format, see the [Extensions Guide](./MxPlot_Extensions_Guide.md).

## In-Memory and On-Demand Loading

A reader that implements `IVirtualLoadable` takes a `LoadingMode`:

| Mode | Behavior |
|---|---|
| `InMemory` | Reads all frames |
| `Virtual` | Reads frames when accessed |
| `Auto` | `Virtual` when the file exceeds `VirtualPolicy.ThresholdBytes` (2 GB) or `ThresholdFrames` (1000 frames) |

The default is `InMemory` for `.mxd` and `Auto` for TIFF.

```csharp
var reader = FormatRegistry.CreateReader(path)!;
if (reader is IVirtualLoadable v) v.LoadingMode = LoadingMode.Virtual;
using var data = reader.Read(path);
```

On-demand data holds the file open, so dispose it (`RequiresDisposal` is `true`). See the [VirtualFrames Guide](./VirtualFrames_Guide.md).

## MxPlot Binary (`.mxd`)

MxPlot's own format: a binary serialization of `MatrixData<T>`. Elements are written as their raw bytes, so every element type round-trips, including `Complex` and [registered structs](./CustomValueTypes_Guide.md) that TIFF, FITS or CSV cannot hold. All frames, the XY scale, units, axes and metadata are kept. To read a registered struct, register it first in the reading application.

Use TIFF, FITS or CSV to exchange data with other software.

A file is a 20-byte header, the pixel data (raw or GZip) and a JSON trailer describing it.

| Way to save | Compression by default |
|---|---|
| `new MxBinaryFormat()` | Off; set `CompressionInWrite` |
| `MatrixDataSerializer.Save(path, data)` | On; pass `compress: false` |

A compressed file cannot be loaded on demand.

## CSV and Text

One file holds one 2D frame as text. Scale, units, axes and metadata are not stored.

```csharp
CsvHandler.Save("data.csv", data);                     // active frame, comma separated

var a = new CsvFormat().Read<double>("data.txt");      // separator and header lines are detected

var layout = CsvLayout.Detect(CsvLayout.ReadSample("data.txt")!); // or detect first, then adjust
var b = CsvHandler.Load<double>("data.txt", layout! with { HeaderLines = 3 });
```

The registry picks `CsvFormat` for `.csv` only; create it yourself for other extensions.

| Setting of `CsvFormat` | Meaning |
|---|---|
| `Separator` | Separator to use. Not set: detected when reading, comma when writing |
| `Layout` | Separator and header lines to read with. Not set: detected |
| `FrameIndex` | Frame to write; `-1` (default) is the active frame |
| `FlipY` | `true` (default): the first line of the file is the top row |

- Detection covers comma, tab, semicolon and spaces. `CsvHandler.Load(path, separator)` does not detect; it uses the given separator, a comma by default.
- With a detected or given `CsvLayout`, quoted fields are supported, a field that cannot be read becomes NaN (0 for integer types), and header lines are kept in the `CSV_HEADER` metadata.
- Decimal commas are not supported.

## FITS

Reads and writes the primary array; dimensions beyond X and Y become axes.

A value in a FITS file is `BZERO + BSCALE * stored`. The element type follows from `BITPIX` and these two keywords:

| `BITPIX` | No scaling | With `BSCALE = 1` and this `BZERO` |
|---|---|---|
| 8 | `byte` | -128: `sbyte` |
| 16 | `short` | 32768: `ushort` |
| 32 | `int` | 2147483648: `uint` |
| 64 | `long` | 9223372036854775808: `ulong` |
| -32 | `float` | |
| -64 | `double` | |

- With any other `BSCALE` / `BZERO`, the values are scaled and read as `double`; integers equal to `BLANK` become NaN. A 64-bit integer beyond 2^53 loses its lowest digits.
- All the types in the table can be saved. Other element types cannot.
- XY scale and axes are restored; files from other software are read through the WCS keywords (`CRVALn`, `CDELTn`, `CRPIXn`, `CUNITn`).
- The original header is kept in the `FITS_HEADER` metadata.

## Images and Movies from the Viewer

PNG and AVI export in `MatrixPlotter` save the rendered view, not the data, and are outside this framework.
