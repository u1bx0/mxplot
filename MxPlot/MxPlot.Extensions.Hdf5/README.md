# MxPlot.Extensions.Hdf5

**HDF5 Export for MatrixData (Powered by PureHDF v2)**

[![NuGet](https://img.shields.io/nuget/v/MxPlot.Extensions.Hdf5?include_prerelease&style=flat-square)](https://www.nuget.org/packages/MxPlot.Extensions.Hdf5)
[![.NET](https://img.shields.io/badge/.NET-10.0%20%7C%208.0-blue)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/badge/license-MIT-green)](LICENSE)

**MxPlot.Extensions.Hdf5** exports `MatrixData<T>` to HDF5 (`.h5`, `.hdf5`) files. It is built on **PureHDF v2** and needs no native HDF5 library.

This package writes files only; to open data again, use other formats like `.mxd` or TIFF.

## ✨ Key Features

- **Pure .NET**: no native dependencies.
- **Multi-dimensional data**: all axes are written as dimensions of one dataset.
- **Scales and units**: X / Y and axis scales, units and tile positions (`FovAxis`) are stored as attributes.
- **Metadata**: every `MatrixData.Metadata` entry is stored, including view settings saved by the viewer.
- **Y orientation**: rows can be written top-first (default) or bottom-first.

---

## 🚀 Quick Start

```csharp
using MxPlot.Core;
using MxPlot.Extensions.Hdf5;

var matrix = new MatrixData<double>(512, 512);
matrix.SetXYScale(-10, 10, -10, 10);
matrix.Metadata["Sample"] = "Test target";
// ... fill data ...

matrix.SaveAs("output.h5", new Hdf5Format());

// With options
var options = new Hdf5Format
{
    GroupPath = "experiment_01", // name of the group (default: "matrix_data")
    FlipY = true                 // write the top row first
};
matrix.SaveAs("output_custom.h5", options);
```

Use a single name for `GroupPath`; nested paths are not supported.

---

## 🗂️ File Layout

With the default group name:

```
/matrix_data                 group (attributes: scales, units, axes, image attributes)
/matrix_data/data            dataset [axis dimensions..., Y, X]
/matrix_data/metadata        group, present only when the data has metadata
/matrix_data/metadata/keys   string dataset
/matrix_data/metadata/values string dataset, in the same order as keys
```

### Attributes

All attributes are attached to the group.

- **Matrix**: `matrix_data_XMin`, `matrix_data_XMax`, `matrix_data_YMin`, `matrix_data_YMax`, `matrix_data_XUnit`, `matrix_data_YUnit`, `matrix_data_ValueType`, `matrix_data_YFlipped`, and others with the same prefix
- **Axes**: `matrix_data_Dim{i}_Name`, `_Count`, `_Min`, `_Max`, `_Unit`, `_IsIndexBased`, `_Type`, where `i` is the dimension of the dataset
- **Image**: names from the HDF5 Image Specification 1.2 (`CLASS`, `IMAGE_VERSION`, `IMAGE_SUBCLASS`, `DISPLAY_ORIGIN`, `IMAGE_MINMAXRANGE`, …), plus `element_size_um`, `UNIT_X`, `UNIT_Y`

The prefix follows the group name: with `GroupPath = "experiment_01"`, it is `experiment_01_`.

---

## 🧩 Axis Order

The dataset dimensions are ordered by the kind of axis, which is judged from its name. From outermost to innermost:

`FOV` → other axes → `Time` → `Z` → `Channel` → `Y` → `X`

```csharp
var matrix = new MatrixData<double>(256, 256, 30);
matrix.DefineDimensions(
    Axis.Time(10, 0, 10, "s"),
    Axis.Channel(3));

// Dataset shape: (10, 3, 256, 256) = [Time, Channel, Y, X]
matrix.SaveAs("multidim.h5", new Hdf5Format());
```

The name match is loose, so check the `matrix_data_Dim{i}_Name` attributes for the order of a file with custom axis names.

### Tiles (`FovAxis`)

The tile layout and the global coordinates of each tile are stored as attributes of the `FovAxis` dimension.

```csharp
var tiled = new MatrixData<ushort>(256, 256, 9);
tiled.DefineDimensions(new FovAxis(3, 3));
tiled.SaveAs("tiled_scan.h5", new Hdf5Format());
```

---

## ⚠️ Limitations

- Export only.
- No compression.
- Axis details beyond those listed above, such as channel colors held by the axis itself, are not written.

---

### 🛡️ License
This project is licensed under the MIT License.
