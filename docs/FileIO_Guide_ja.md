# ファイル入出力ガイド

> 最終更新: 2026-12-28

`MxPlot.Core`のファイル読み書きの仕組みです。コアは枠組みと3つの内蔵形式を持ち、`MxPlot.Extensions.*`の各パッケージは同じ枠組みに形式を追加します。

## 設計

ファイル形式は、次のインターフェースの一方または両方を実装したクラスです。

| インターフェース | 役割 |
|---|---|
| `IMatrixDataReader` | `Read(path)`は`IMatrixData`を、`Read<T>(path)`は`MatrixData<T>`を返す |
| `IMatrixDataWriter` | `MatrixData<T>`を書き出す |

どちらも`IFileFormatDescriptor`（形式名、拡張子、ダイアログのフィルター）を継承します。

それ以上の機能は、機能ごとのインターフェースで表します。使う前に実装しているかを確認します。

| インターフェース・メンバー | 機能 |
|---|---|
| `IProgressReportable` | 進捗の通知 |
| `IVirtualLoadable` | 一括読み込みとオンデマンド読み込みの選択 |
| `ICompressible` | 書き出し時の圧縮の切り替え |
| `IMatrixDataReader.CancellationToken` | 読み込みの中止（`IsCancellable`が`true`の場合） |

`FormatRegistry`は登録された形式を管理し、操作のたびに新しいインスタンスを作ります。

## 読み書き

形式がわかっている場合は、直接指定します。

```csharp
var data = MatrixData<float>.Load("input.mxd", new MxBinaryFormat());
data.SaveAs("output.csv", new CsvFormat());
```

拡張子から選ぶ場合は、レジストリに問い合わせます。

```csharp
var reader = FormatRegistry.CreateReader(path)
    ?? throw new NotSupportedException($"No reader for {path}");
using IMatrixData data = reader.Read(path);   // 要素の型はファイルから決まる

var writer = FormatRegistry.CreateWriter("copy.mxd");
if (writer != null) data.SaveAs("copy.mxd", writer);
```

`Read<T>`と`MatrixData<T>.Load`では、`T`がファイルに合っている必要があります。型がわからない場合は`Read`を使います。

ファイルダイアログは、`FormatRegistry.ReaderDescriptors` / `WriterDescriptors`、`GetOpenDialogFilter()`、`GetSaveDialogFilter()`を使って、登録された形式から作れます。

## 対応形式

| 形式 | 拡張子 | パッケージ | 読み込み | 書き出し | オンデマンド読み込み |
|---|---|---|:---:|:---:|:---:|
| MxPlot Binary | `.mxd` | Core | ✓ | ✓ | ✓（非圧縮） |
| CSV・テキスト | `.csv` | Core | ✓ | ✓ | — |
| FITS | `.fits`、`.fit`、`.fts` | Core | ✓ | ✓ | — |
| OME-TIFF | `.ome.tif`、`.ome.tiff`、`.ome` | [Tiff](../MxPlot/MxPlot.Extensions.Tiff/README.md) | ✓ | ✓ | ✓ |
| TIFF（ImageJ互換） | `.tif`、`.tiff` | [Tiff](../MxPlot/MxPlot.Extensions.Tiff/README.md) | ✓ | ✓ | ✓ |
| HDF5 | `.h5`、`.hdf5` | [Hdf5](../MxPlot/MxPlot.Extensions.Hdf5/README.md) | — | ✓ | — |
| 画像 | `.png`、`.jpg`、`.jpeg`、`.bmp`、`.gif`、`.webp` | [Images](../MxPlot/MxPlot.Extensions.Images/README.md) | ✓ | — | — |

複数の形式がパスに一致する場合は、拡張子が長いほうを使います（`.tif`より`.ome.tif`）。

## 拡張形式

レジストリは、アプリケーションのフォルダーにある`MxPlot.Extensions.*.dll`をすべて読み込むので、パッケージを参照するだけで使えます。別の場所や別の名前のDLLは、次のように登録します。

```csharp
FormatRegistry.ScanAndRegister(directory, "MyCompany.*.dll");
FormatRegistry.Register<MyFormat>();   // または RegisterReader<T> / RegisterWriter<T>
```

形式の実装方法は、[拡張開発ガイド](./MxPlot_Extensions_Guide_ja.md)を参照してください。

## 一括読み込みとオンデマンド読み込み

`IVirtualLoadable`を実装するリーダーは、`LoadingMode`を指定できます。

| モード | 動作 |
|---|---|
| `InMemory` | 全フレームを読み込む |
| `Virtual` | アクセスされたフレームを読み込む |
| `Auto` | ファイルが`VirtualPolicy.ThresholdBytes`（2 GB）か`ThresholdFrames`（1000フレーム）を超える場合は`Virtual` |

既定値は、`.mxd`が`InMemory`、TIFFが`Auto`です。

```csharp
var reader = FormatRegistry.CreateReader(path)!;
if (reader is IVirtualLoadable v) v.LoadingMode = LoadingMode.Virtual;
using var data = reader.Read(path);
```

オンデマンドのデータはファイルを開いたままにするので、破棄してください（`RequiresDisposal`が`true`）。詳しくは[VirtualFrames Guide](./VirtualFrames_Guide.md)を参照してください。

## MxPlot Binary（`.mxd`）

MxPlotの独自形式で、`MatrixData<T>`をバイナリでシリアライズしたものです。要素はバイト列のまま書き出すので、TIFF、FITS、CSVでは保存できない`Complex`や[登録した構造体](./CustomValueTypes_Guide.md)も含め、どの要素型でも保存して元に戻せます。全フレーム、XYスケール、単位、軸、メタデータも保持します。登録した構造体を読むには、読み込む側のアプリケーションでも先に登録しておきます。

他のソフトウェアとのデータ交換には、TIFF、FITS、CSVを使います。

ファイルは、20バイトのヘッダー、画素データ（非圧縮またはGZip）、内容を記述するJSONのトレーラーで構成されます。

| 保存方法 | 圧縮の既定値 |
|---|---|
| `new MxBinaryFormat()` | オフ（`CompressionInWrite`で指定） |
| `MatrixDataSerializer.Save(path, data)` | オン（`compress: false`で指定） |

圧縮したファイルは、オンデマンドで読み込めません。

## CSV・テキスト

1ファイルに2次元の1フレームをテキストで保存します。スケール、単位、軸、メタデータは保存しません。

```csharp
CsvHandler.Save("data.csv", data);                     // アクティブなフレームをカンマ区切りで保存

var a = new CsvFormat().Read<double>("data.txt");      // 区切り文字とヘッダー行は自動判定

var layout = CsvLayout.Detect(CsvLayout.ReadSample("data.txt")!); // 判定してから調整することも可能
var b = CsvHandler.Load<double>("data.txt", layout! with { HeaderLines = 3 });
```

レジストリが`CsvFormat`を選ぶのは`.csv`だけです。他の拡張子では、直接指定します。

| `CsvFormat`の設定 | 意味 |
|---|---|
| `Separator` | 区切り文字。指定しなければ、読み込みは自動判定、書き出しはカンマ |
| `Layout` | 読み込みに使う区切り文字とヘッダー行数。指定しなければ自動判定 |
| `FrameIndex` | 書き出すフレーム。`-1`（既定）はアクティブなフレーム |
| `FlipY` | `true`（既定）：ファイルの1行目が一番上の行 |

- 自動判定する区切り文字は、カンマ、タブ、セミコロン、空白です。`CsvHandler.Load(path, separator)`は判定せず、指定の区切り文字（既定はカンマ）を使います。
- `CsvLayout`（自動判定または指定）で読む場合は、引用符付きの値に対応し、読めない値はNaN（整数型は0）になります。ヘッダー行はメタデータの`CSV_HEADER`に残ります。
- 小数点にカンマを使う形式には対応していません。

## FITS

プライマリ配列を読み書きします。XとY以外の次元は軸になります。

FITSファイルの値は`BZERO + BSCALE * 格納値`です。要素の型は、`BITPIX`とこの2つのキーワードで決まります。

| `BITPIX` | 換算なし | `BSCALE = 1`で、この`BZERO`の場合 |
|---|---|---|
| 8 | `byte` | -128：`sbyte` |
| 16 | `short` | 32768：`ushort` |
| 32 | `int` | 2147483648：`uint` |
| 64 | `long` | 9223372036854775808：`ulong` |
| -32 | `float` | |
| -64 | `double` | |

- それ以外の`BSCALE` / `BZERO`では、換算した値を`double`で読みます。`BLANK`と同じ整数はNaNになります。2の53乗を超える64ビット整数は、下の桁が落ちます。
- 表にある型はすべて保存できます。その他の型は保存できません。
- XYスケールと軸は復元されます。他のソフトウェアのファイルは、WCSキーワード（`CRVALn`、`CDELTn`、`CRPIXn`、`CUNITn`）から読み取ります。
- 元のヘッダーはメタデータの`FITS_HEADER`に残ります。

## ビューアーからの画像・動画の書き出し

`MatrixPlotter`のPNG・AVI書き出しは、データではなく描画した画面を保存するもので、この枠組みの対象外です。
