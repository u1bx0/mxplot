# MxPlot 拡張開発ガイド

**バージョン対応日：** 2026-12-01
**対象読者：** MxPlot を外部 DLL で拡張したい開発者

---

## 1. はじめに

MxPlot は 4 種類の外部拡張ポイントを持っています。
外部 DLL を配置するだけで、アプリケーションを再コンパイルすることなく機能を追加できます。

| 拡張ポイント | 何を追加できるか | 必要な参照 |
|---|---|---|
| **IMatrixDataReader / IMatrixDataWriter** | 対応ファイルフォーマット | `MxPlot.Core` のみ |
| **IMatrixPlotterPlugin** | MatrixPlotter が持つデータへの独自の処理（Plugins タブ） | `MxPlot.UI.Avalonia` |
| **IMatrixPlotterFeature**（0.8.0 以降） | MatrixPlotter を起点にした、UI を含む機能強化（メニュー項目） | `MxPlot.UI.Avalonia` |
| **IMxPlotAppPlugin** | MxPlot.App（ダッシュボード）の Tools メニューにコマンド追加 | `MxPlot.App` |

### プラグインと Feature の使い分け

| やりたいこと | 使うもの |
|---|---|
| ウィンドウが持つ `MatrixData<T>` に何かをする（データを受け取って処理し、結果を返す・表示する） | `IMatrixPlotterPlugin`。簡易な窓口です（4 節） |
| `MatrixPlotter` 自体が必要なことをする（表示の設定、変化への追従、関連づけたウィンドウ、UI の追加） | `IMatrixPlotterFeature`（5 節） |

**プラグインは、ウィンドウの中に手を伸ばさないでください。** `IMatrixPlotterContext.Owner` は、ダイアログの owner に
するためのものです。`MatrixPlotter` に cast すればほとんど何でもできますが、プラグインの契約の外であり、どの版で
動かなくなってもおかしくありません。そうしたことは、Feature として実装してください。

---

## 2. 実装状況

現時点での実装状況を正直に記載します。

| 機能 | 実装状況 | 備考 |
|---|---|---|
| `FormatRegistry.ScanAndRegister()` | ✅ 動作 | 起動時に自動実行 |
| `MatrixPlotterPluginRegistry.LoadFromDirectory()` | ✅ 動作 | 起動時に自動実行 |
| `MxPlotAppPluginRegistry.LoadFromDirectory()` | ✅ 動作 | 起動時に自動実行 |
| `FormatRegistry` の起動時自動スキャン | ✅ 動作 | `MxPlot.Extensions.*.dll` を自動検出 |
| Plugin Registry の起動時自動スキャン | ✅ 動作 | MxPlot.App が、すべての Add-on ルートの `plugins/` を自動スキャン（9 節） |
| Feature の起動時自動スキャン | ✅ 動作（0.8.0 以降） | 同じフォルダから読み、`MatrixPlotterFeatureRegistry` に登録 |

---

## 3. ファイルフォーマット拡張

これらの形式が組み込まれる枠組みは、[ファイル入出力ガイド](./FileIO_Guide_ja.md)を参照してください。

### 3.1 概要

最も移植性が高い拡張ポイントです。`MxPlot.Core` のみへの参照で実装でき、
ファイル名が `MxPlot.Extensions.{名前}.dll` であれば起動時に自動登録されます。

### 3.2 プロジェクト設定

```xml
<!-- MyPlugin.csproj -->
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <!-- 出力 DLL 名を規約に従う: MxPlot.Extensions.{Name}.dll -->
    <AssemblyName>MxPlot.Extensions.Zarr</AssemblyName>
  </PropertyGroup>
  <ItemGroup>
    <!-- MxPlot.Core のみ参照すれば OK -->
    <PackageReference Include="MxPlot.Core" Version="x.x.x" />
    <!-- または直接参照 -->
    <!-- <ProjectReference Include="..\..\MxPlot.Core\MxPlot.Core.csproj"/> -->
  </ItemGroup>
</Project>
```

### 3.3 Reader の実装例

```csharp
using MxPlot.Core;
using MxPlot.Core.IO.Formats;
using System.Collections.Generic;

namespace MxPlot.Extensions.Zarr
{
    /// <summary>
    /// Zarr 形式のリーダー実装例。
    /// DLL 名が MxPlot.Extensions.Zarr.dll であれば起動時に自動登録される。
    /// </summary>
    public sealed class ZarrFormat : IMatrixDataReader, IMatrixDataWriter
    {
        // ── IFileFormatDescriptor ────────────────────────────────────────

        public string FormatName => "Zarr";
        public IReadOnlyList<string> Extensions { get; } = [".zarr"];

        // ── IMatrixDataReader ────────────────────────────────────────────

        // IMatrixDataReaderの必須メンバー。使わなくても実装は必須 — CancellationToken.None
        // （structの既定値）で問題ない。
        public CancellationToken CancellationToken { get; set; }

        // 型を指定して読む版。ファイルの実データ型と異なる場合は例外にする。
        public MatrixData<T> Read<T>(string filePath) where T : unmanaged
        {
            IMatrixData raw = Read(filePath);
            if (raw is MatrixData<T> typed) return typed;
            throw new InvalidOperationException(
                $"File contains '{raw.ElementType.Name}' data, but '{typeof(T).Name}' was requested.");
        }

        // 型を問わず読む版。呼び出し側がファイルの実データ型を知らない場合に使う。
        public IMatrixData Read(string path)
        {
            // 実際の読み込みロジックをここに実装
            var md = new MatrixData<float>(256, 256);
            // ...
            return md;
        }

        // ── IMatrixDataWriter ────────────────────────────────────────────

        // accessorは書き込み先（MMFなど）の裏側ストレージへのアクセスを提供する。結果全体をRAM上に
        // 組み立てずにストリーミングで書き込む実装向けで、使わない場合は無視してよい。
        public void Write<T>(string filePath, MatrixData<T> data, IBackendAccessor accessor) where T : unmanaged
        {
            // 実際の書き込みロジックをここに実装
        }
    }
}
```

#### オプション：進捗報告対応

重いファイル（大容量バイナリなど）は `IProgressReportable` を実装すると
MxPlot の UI がプログレスバーを自動表示します。

**符号規約（重要）：**

`IProgress<int>` の報告値には専用の符号規約があります。
インターフェイスに `TotalFrames` プロパティを持たせると
ヘッダー解析前に総数が確定しないフォーマットで困るため、
代わりに**最初の1回だけ負値で総数を通知する**方式を採用しています。

| 呼び出し | 値 | 意味 |
|---|---|---|
| ループ前に1回 | `-totalFrames`（負値） | 総フレーム数を宣言 |
| フレーム完了後 | `i`（0-based） | i+1 番目が完了 |
| 完了後（省略可） | `totalFrames` | 表示は変わらない。UI は、最後のフレームから処理が戻るまで「finishing…」と表示する |

```csharp
public sealed class ZarrFormat : IMatrixDataReader, IProgressReportable
{
    public IProgress<int>? ProgressReporter { get; set; }

    public IMatrixData Read(string path)
    {
        // ヘッダーを解析して総フレーム数を確定させてから通知
        int frameCount = ReadFrameCount(path);

        ProgressReporter?.Report(-frameCount);   // ① 負値で総数を宣言

        for (int i = 0; i < frameCount; i++)
        {
            // ... i 番目のフレームを読む ...
            ProgressReporter?.Report(i);         // ② 0-based インデックスを報告
        }
        // UI は finally ブロックでプログレスバーを消すため、完了報告は省略可
        return result;
    }
}
```

#### オプション：キャンセル対応

`CancellationToken` プロパティ自体は必須（上の基本サンプル参照）ですが、MxPlot の UI が Cancel
ボタンを出してトークンを実際に設定するのは、リーダー側が「本当にチェックしている」と宣言した場合
だけです。既定 `false` の `IsCancellable` を `true` にオーバーライドし、フレーム境界で
`ThrowIfCancellationRequested()` を呼びます。

```csharp
public sealed class ZarrFormat : IMatrixDataReader
{
    public CancellationToken CancellationToken { get; set; }
    public bool IsCancellable => true;

    public IMatrixData Read(string path)
    {
        for (int i = 0; i < frameCount; i++)
        {
            CancellationToken.ThrowIfCancellationRequested(); // ← フレーム境界でチェック
            // ... i 番目のフレームを読む ...
        }
        return result;
    }
}
```

`IsCancellable` を既定の `false` のままにする（プロパティは持つがチェックしない）のも問題ありません。
`CancellationToken.None` が struct 自体の既定値なので、未使用のコストはゼロです。

#### オプション：仮想読み込み対応

数 GB を超えるファイルはオンデマンド読み込みを検討してください。
`IVirtualLoadable` を実装すると MxPlot の「Virtual / InMemory 選択ダイアログ」に対応します。

```csharp
public sealed class ZarrFormat : IMatrixDataReader, IVirtualLoadable
{
    public LoadingMode LoadingMode { get; set; } = LoadingMode.Auto;

    public IMatrixData Read(string path)
    {
        if (LoadingMode == LoadingMode.Virtual)
            return ReadVirtual(path);   // オンデマンドフレームリスト
        return ReadInMemory(path);
    }
}
```

### 3.4 仮想読み込み（Virtual Mode）の詳細実装

「Virtual Mode」とは、ファイル全体を RAM に読み込まず、
フレームを **オンデマンドで読み込む** モードです。
非圧縮ファイルではメモリマップドファイル（MMF）経由で読み込み、この節ではその実装を説明します。
数 GB を超えるファイルに有効です。

フレーム単位で独立に圧縮されている場合（圧縮マルチ IFD の TIFF など）は MMF を使えませんが、
`VirtualFrames<T>` を継承して `ReadFrame(index, ct)` で 1 フレームをデコードする実装にすれば、
遅延読み込みは可能です。参考実装は `MxPlot.Extensions.Tiff` の `TiffDecodedFrames<T>` です。

#### 前提：Virtual Mode に適したフォーマットの条件

| 条件 | 説明 |
|---|---|
| **ランダムアクセス可能** | 各フレームのバイトオフセットが事前にわかる（非圧縮バイナリ等） |
| **非圧縮** または **フレーム単位で独立して展開可能** | 圧縮ストリームをシーケンシャルにしか読めないフォーマットは不可 |
| **固定レイアウト** | フレーム i のオフセットをスキャンできる |

FITS や Raw Binary はこの条件を満たします。
フレームが JPEG/PNG 圧縮されている場合、MMF ルートは使えません（上記の `VirtualFrames<T>` 継承による遅延デコードか、InMemory を選びます）。

#### 実装パターン

Virtual 読み込みの実装は **2 ステップ** です。

**Step 1：ファイルをスキャンしてオフセットテーブルを構築**（ピクセルデータは読まない）

```csharp
// 戻り値: offsets[frameIndex][stripIndex], byteCounts[frameIndex][stripIndex]
// 非圧縮の場合は stripIndex は常に 0 のみ（1 フレーム = 1 ストリップ）
private static (long[][] offsets, long[][] byteCounts) ScanOffsets(
    string path, int frameCount, int width, int height, int bytesPerPixel)
{
    var offsets    = new long[frameCount][];
    var byteCounts = new long[frameCount][];
    long frameBytes = (long)width * height * bytesPerPixel;

    // フォーマット固有のヘッダーサイズを読み、フレームデータ開始位置を決定
    long dataStart = ReadHeaderSize(path); // フォーマット依存の実装

    for (int i = 0; i < frameCount; i++)
    {
        offsets[i]    = [dataStart + i * frameBytes];
        byteCounts[i] = [frameBytes];
    }
    return (offsets, byteCounts);
}
```

**Step 2：`StrippedMmfFrames<T>` を構築して `MatrixData<T>` に渡す**

```csharp
public IMatrixData ReadVirtual(string path)
{
    // ① ヘッダー情報だけ読む（軽い処理）
    var (width, height, frameCount, bytesPerPixel) = ReadHeaderInfo(path);

    // ② オフセットテーブルをスキャン（ピクセルは読まない）
    var (offsets, byteCounts) = ScanOffsets(path, frameCount, width, height, bytesPerPixel);

    // ③ StrippedMmfFrames を生成（MMF はここで開かれる）
    //    isYFlipped: ファイルが上の行から格納されているなら true（下記「Y 方向の向き」参照）
    //    isBigEndian: ファイルのバイトオーダー。ホストと異なる場合だけ自動でスワップされる
    var vf = new StrippedMmfFrames<float>(
        path, width, height, offsets, byteCounts, isYFlipped: false, isBigEndian: false);

    // ④ MatrixData に渡す（所有権は MatrixData に移転、Dispose は自動）
    var md = MatrixData<float>.CreateAsVirtualFrames(width, height, vf);
    md.SetXYScale(...);
    return md;
}
```

#### `IVirtualLoadable` の実装

```csharp
public sealed class MyFormat : IMatrixDataReader, IVirtualLoadable
{
    public LoadingMode LoadingMode { get; set; } = LoadingMode.Auto;

    public IMatrixData Read(string path)
    {
        var (width, height, frameCount) = ReadHeaderInfo(path);

        // Auto の場合、ファイルサイズとフレーム数で自動判定
        long fileBytes = new FileInfo(path).Length;
        var mode = VirtualPolicy.Resolve(LoadingMode, fileBytes, frameCount);

        return mode == LoadingMode.Virtual
            ? ReadVirtual(path, width, height, frameCount)
            : ReadInMemory(path, width, height, frameCount);
    }
}
```

`VirtualPolicy.Resolve` は以下のどちらかが満たされると Virtual を選びます：
- ファイルサイズが `VirtualPolicy.ThresholdBytes`（デフォルト 2 GB）を超える
- フレーム数が `VirtualPolicy.ThresholdFrames`（デフォルト 1000）を超える

どちらの閾値もアプリ側から実行時に変更できます。

#### マルチストリップとタイル：どちらを使うか

| レイアウト | クラス | 典型的なフォーマット |
|---|---|---|
| **ストリップ**（1 フレーム = 1〜N 行のまとまり） | `StrippedMmfFrames<T>` | FITS, Raw Binary, ストリップ TIFF |
| **タイル**（1 フレーム = M×N タイルのまとまり） | `TiledMmfFrames<T>` | タイル TIFF, 大型顕微鏡フォーマット |

**ストリップの場合**（`StrippedMmfFrames<T>`）：

```csharp
// offsets[frameIndex][stripIndex] — 行のまとまりごとのオフセット
// 非圧縮の場合は stripIndex = 0 のみ（1 フレーム 1 ストリップ）
var vf = new StrippedMmfFrames<float>(
    path, width, height, offsets, byteCounts, isYFlipped: false, isBigEndian: false);
```

**タイルの場合**（`TiledMmfFrames<T>`）：

```csharp
// offsets[frameIndex][tileIndex] — tileIndex は左→右、上→下の順
// tileWidth, tileHeight はフォーマット固有のタイルサイズ
var vf = new TiledMmfFrames<ushort>(
    path, imageWidth, imageHeight,
    tileWidth, tileHeight,
    offsets, byteCounts, isYFlipped: false, isBigEndian: false);

// 右端・下端のタイルはパディングを持つ場合があるが、
// TiledMmfFrames がクリッピングを自動処理する
```

タイルフォーマットでは `offsets[frameIndex]` の各要素が  
`tilesAcross × tilesDown` 個のタイルオフセットに対応します。

#### キャッシュの設定

デフォルトでは、キャッシュサイズは空きメモリとフレームサイズから自動で決まり
（`VirtualCachePolicy`、16〜8192 フレーム）、`NeighborStrategy` が近傍フレームを先読みします。
必要に応じて変更できます。

```csharp
vf.CacheCapacity = 32;                                                // キャッシュサイズを変更
vf.CacheStrategy = new NeighborStrategy(lookAhead: 4, lookBehind: 2); // 先読みを調整
```

#### Y 方向の向き

MatrixData は左下原点（0 行目が一番下の行）です。ファイルが上の行から格納されている場合は
`isYFlipped: true` にすると、読み出し時に行の順序が反転されます。

| フォーマット | ファイル内の行順 | `isYFlipped` |
|---|---|---|
| TIFF | 上の行から | `true` |
| FITS | 下の行から | `false` |
| BMP（高さが正の値） | 下の行から | `false` |

---

### 3.5 配置場所

```
MxPlot.App.exe
MxPlot.Core.dll
MxPlot.Extensions.Zarr.dll    ← exe と同じディレクトリに置くだけ
```

`FormatRegistry` の静的コンストラクタが起動時に `MxPlot.Extensions.*.dll` を
`AppContext.BaseDirectory` から自動スキャンします。アプリ側のコード変更は不要です。

---

## 4. MatrixPlotter プラグイン（IMatrixPlotterPlugin）

### 4.1 概要

**MatrixPlotter が持つデータに、独自の処理をする**ための窓口です。ウィンドウの **Plugins タブ**にコマンドを追加し、
`IMatrixPlotterContext` を通して、データ、表示範囲、結果の新しいウィンドウ、フレームの描画を扱います。独自の
ダイアログやウィンドウも表示できます。

ウィンドウ自体の機能を強化する場合（表示の設定に追従する別のビューアなど）は、
[Feature](#5-matrixplotter-featureimatrixplotterfeature) を使います。データと context だけで書けるなら、
プラグインにしてください。

### 4.2 プロジェクト設定

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <AssemblyName>MyCompany.MxPlotPlugin.GaussianFit</AssemblyName>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="MxPlot.UI.Avalonia" Version="x.x.x" />
  </ItemGroup>
</Project>
```

### 4.3 実装例

```csharp
using MxPlot.Core;
using MxPlot.UI.Avalonia.Plugins;

namespace MyCompany.MxPlotPlugin.GaussianFit
{
    /// <summary>
    /// MatrixPlotter の Plugins タブに表示されるコマンド。
    /// ユーザーがクリックすると Run() が UI スレッドで呼ばれる。
    /// </summary>
    public sealed class GaussianFitPlugin : IMatrixPlotterPlugin
    {
        public string CommandName => "Gaussian Fit";
        public string Description => "現在のフレームにガウス関数をフィットします。";

        // グループ化したい場合は GroupName を返す（省略可）
        public string? GroupName => "Analysis";

        public void Run(IMatrixPlotterContext ctx)
        {
            var data = ctx.Data;

            // 重い処理はバックグラウンドスレッドで実行する
            // ctx.Owner はダイアログのオーナーウィンドウとして使用可能
            var result = RunGaussianFit(data);

            // 結果を新しいウィンドウで表示
            ctx.WindowService.ShowMatrixPlotter(result, "Gaussian Fit Result");
        }

        private IMatrixData RunGaussianFit(IMatrixData data)
        {
            // ... 実際のフィット処理 ...
            return data; // 仮
        }
    }
}
```

#### グループ化の例

```csharp
// 同じ GroupName を返すと Plugins タブでサブグループに折りたたまれる
public string? GroupName => "Deconvolution";
public string CommandName => "Wiener Filter";

public string? GroupName => "Deconvolution";
public string CommandName => "Richardson-Lucy";
```

#### source に追従する Window を開く（Live）

`ctx.WindowService.ShowMatrixPlotter` が開くのは、固定の結果を表示する Window です。source の Window に追従して
更新され続ける Window を開くには、`ctx.ShowLiveMatrixPlotter` を呼びます。source のアクティブな frame が
変わるか、データが Refresh されるたびに、渡した transform で再計算され、source を閉じると一緒に閉じます。

```csharp
public void Run(IMatrixPlotterContext ctx)
{
    var initial = new MatrixData<double>(ctx.Data.XCount, ctx.Data.YCount);

    IDisposable handle = ctx.ShowLiveMatrixPlotter(initial, "Doubled", (input, ct) =>
    {
        // input.Frame  : アクティブな frame（source が Composite の間は channel cube 全体）
        // input.Source : source の全データ。ほかの frame も参照したい transform 用
        var frame = input.Frame;
        var result = new MatrixData<double>(frame.XCount, frame.YCount);
        var src = frame.GetFrameAsDoubleSpan(frame.ActiveIndex);
        var dst = result.GetArray(0);
        for (int i = 0; i < dst.Length; i++) dst[i] = src[i] * 2;
        return result;
    });
}
```

- transform はバックグラウンドスレッドで動きます。実行中に source がまた変わると、その呼び出しは `ct` で
  キャンセルされるので、長い計算では `ct` を見てください。`ShowLiveMatrixPlotter` 自体は UI スレッドで呼びます。
- `input` は読み取り専用として扱ってください。
- `null` を返すと、その変更では Window をそのままにします。
- 結果の型や shape は、`initial` と違っていてかまいません。
- `double` のアクセサ（`GetFrameAsDoubleSpan` など）で書いた transform は、`MatrixData<double>` を返します。
  source の要素型を保ちたい場合は、アルゴリズムが型を知っている必要があるので、`IMatrixDataOperation`
  経由で実行します（`MxPlot.Core/IOperation.cs` を参照）。
- 返された handle を Dispose すると、Window が閉じて追従も終わります。
- 使えるのは `IMatrixPlotterPlugin` だけです。`IMxPlotAppPlugin` には、追従する source の Window がありません。

### 4.4 登録方法

#### 方法 A：プログラムからの直接登録

```csharp
using MxPlot.UI.Avalonia.Plugins;

// アプリ起動時に一度だけ呼ぶ
MatrixPlotterPluginRegistry.AddPlugin(new GaussianFitPlugin());
```

#### 方法 B：DLL ディレクトリからの自動スキャン

```csharp
// アプリ起動時（App.axaml.cs の OnFrameworkInitializationCompleted など）
var pluginsDir = Path.Combine(AppContext.BaseDirectory, "plugins");
MatrixPlotterPluginRegistry.LoadFromDirectory(pluginsDir);
```

**配置場所の例：**
```
MxPlot.App.exe
plugins/
  MyCompany.MxPlotPlugin.GaussianFit.dll    ← ここに置く
  MyCompany.MxPlotPlugin.Deconvolution.dll
```

MxPlot.App は起動時にプラグインを自動的に読み込みます。MxPlot.App をそのまま使う場合、アプリ開発者は
何もする必要はなく、プラグイン DLL を Add-on ルートの `plugins/` フォルダに置くだけで動作します（9 節）。
方法 A の直接登録は、MxPlot.App を使わず自前のホストアプリを作る場合など、この自動スキャンに乗らない
ケースで使います。

---

## 5. MatrixPlotter Feature（IMatrixPlotterFeature）

### 5.1 概要

**MatrixPlotter を起点にした、UI を含む機能強化**のための窓口です（別の種類のビューアなど）。Feature はメニュー項目
（今は Data タブの View グループ）を追加し、`MatrixPlotter` そのものを受け取ります。ウィンドウの public な API を
使って、データと表示の設定を読み、変化に追従し、関連づけたウィンドウを開けます。0.8.0 以降で使えます。

### 5.2 プロジェクト設定

プラグインと同じです（4.2 節）。`MxPlot.UI.Avalonia` のパッケージを参照するクラスライブラリを作ります。

### 5.3 実装例

```csharp
using Avalonia.Controls;
using MxPlot.UI.Avalonia;
using MxPlot.UI.Avalonia.Features;
using MxPlot.UI.Avalonia.Views;

namespace MyCompany.MxPlotFeature.Statistics
{
    public sealed class StatisticsFeature : IMatrixPlotterFeature
    {
        public string Label => "Open Statistics View";
        public FeatureMenuLocation Location => FeatureMenuLocation.DataView;
        public string? Description => "Shows statistics in a window linked to this one.";

        // null なら使える。それ以外は項目が無効になり、理由が表示される。
        public string? WhyUnavailable(MatrixPlotter plotter)
            => plotter.MatrixData is null ? "There is no data." : null;

        public void Open(MatrixPlotter plotter)
        {
            var window = new StatisticsWindow(plotter);   // 自作の Avalonia の Window
            plotter.Closed += OnSourceClosed;
            window.Closed += (_, _) => plotter.Closed -= OnSourceClosed;

            // MxPlot.App などのダッシュボードが、親の下に一覧できるようにする。
            PlotWindowNotifier.NotifyCreated(window);
            PlotWindowNotifier.SetParentLink(window, plotter);
            window.Show();

            void OnSourceClosed(object? sender, EventArgs e) => window.Close();
        }
    }
}
```

Feature のインスタンスは 1 つで、すべてのウィンドウに使われます。ウィンドウごとの状態は、ウィンドウに関連づけて
持ってください（`ConditionalWeakTable<MatrixPlotter, T>` など）。`WhyUnavailable` はメニューを作るたびに呼ばれるので、
すぐに返してください。

### 5.4 親ウィンドウへの追従

| `MatrixPlotter` の event | 使いみち |
|---|---|
| `MatrixDataChanged`、`Closed` | 別のデータになった、またはウィンドウが閉じた |
| `Refreshed` | 描き直す。`MatrixData` も確認する（別のウィンドウに追従するウィンドウは、`MatrixDataChanged` なしでデータを差し替える） |
| `ViewUpdated`、`ViewModel.PropertyChanged` | 表示の設定が変わった。event の時点ではそろっていないことがあるので、後で読む（`Dispatcher.UIThread.Post`） |

親ウィンドウのデータは dispose せず、自分のウィンドウを閉じるときに購読を外してください。

### 5.5 登録方法

```csharp
// 直接登録（MatrixPlotter を組み込むアプリ）
MatrixPlotterFeatureRegistry.Add(new StatisticsFeature());

// アセンブリ内のすべての Feature
MatrixPlotterFeatureRegistry.LoadFromAssembly(assembly);
```

MxPlot.App は起動時に、すべての Add-on ルートの `plugins/` から Feature を登録します（9 節）。

### 5.6 バージョンと依存関係

プラグインと Feature に共通です。

- アプリ側の MxPlot のライブラリは、参照したものと同じか、新しいバージョンである必要があります。
- Feature は、プラグインよりずっと広い API に依存できます。MxPlot を更新したら、再ビルドして確認してください。
- クラスライブラリは、既定では NuGet の依存 DLL を出力にコピーしません。`CopyLocalLockFileAssemblies` を `true` にし、
  アプリが持たない DLL は、自分の DLL と一緒に置いてください。

---

## 6. MxPlot.App プラグイン（IMxPlotAppPlugin）

### 6.1 概要

MxPlot ダッシュボード（メインウィンドウ）の **☰ → Tools メニュー**にコマンドを追加します。
「現在開いているすべてのデータセット」にアクセスできるため、
複数ウィンドウにまたがる処理や、ファイルの一括エクスポートなどに向いています。

### 6.2 プロジェクト設定

`MxPlot.App` はリファレンスアプリケーションであってライブラリではないため、NuGetパッケージとしては
公開されていません。`IMxPlotAppPlugin`/`IMxPlotAppContext` は、代わりに`MxPlot.App.Plugins`という、
他に依存を持たない小さな専用パッケージに入っています。

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <!-- MxPlot.App自体のTFMと一致させる必要がある — プラグインDLLはMxPlot.App自身のプロセスに
         （Assembly.LoadFromで）読み込まれるため、TFMが一致しないと読み込めない。 -->
    <TargetFramework>net10.0</TargetFramework>
    <AssemblyName>MyCompany.MxPlotAppPlugin.BatchExport</AssemblyName>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="MxPlot" Version="x.x.x" />
    <PackageReference Include="MxPlot.App.Plugins" Version="x.x.x" />
  </ItemGroup>
</Project>
```

### 6.3 実装例

```csharp
using Avalonia.Platform.Storage;
using MxPlot.App.Plugins;
using MxPlot.Core;
using MxPlot.Core.IO.Formats;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace MyCompany.MxPlotAppPlugin.BatchExport
{
    /// <summary>
    /// 現在開いているすべてのデータを一括で CSV エクスポートするプラグイン。
    /// </summary>
    public sealed class BatchCsvExportPlugin : IMxPlotAppPlugin
    {
        public string CommandName => "Batch CSV Export";
        public string Description => "すべての開いているデータセットを CSV に書き出します。";

        public void Run(IMxPlotAppContext ctx)
        {
            var datasets = ctx.OpenDatasets;
            if (datasets.Count == 0) return;

            // ctx.Owner でダイアログオーナーを取得
            // ctx.SelectedDatasets で選択中のみ対象にすることも可能
            foreach (var data in datasets)
            {
                var path = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                    $"{data.XCount}x{data.YCount}.csv");

                // dataはIMatrixData（呼び出し側は要素型を知らない）なので、
                // IMatrixDataWriter.Write<T>を直接ではなく、IMatrixData.SaveAs経由で呼ぶ。
                var writer = FormatRegistry.CreateWriter(path);
                if (writer != null) data.SaveAs(path, writer);
            }
        }
    }
}
```

`IMxPlotAppPlugin` にも任意の `GroupName` があります。同じ non-null なグループ名を返すプラグインは、
トップレベルではなく Tools メニュー内の共有サブメニューにまとめられます。`IMatrixPlotterPlugin` の
Plugins タブでのグループ化（4.3 節）と同じパターンです。

#### ファイルダイアログを使う例（async 版）

`Run()` は UI スレッドで呼ばれますが、async にすることで
Avalonia のダイアログ API を使えます。

```csharp
public async void Run(IMxPlotAppContext ctx)
{
    // ctx.Owner を使ってファイル保存ダイアログを開く
    if (ctx.Owner is null) return;
    var sp = ctx.Owner.StorageProvider;
    var file = await sp.SaveFilePickerAsync(new FilePickerSaveOptions
    {
        Title = "Save Result",
        SuggestedFileName = "result.csv",
    });
    if (file is null) return;

    var path = file.TryGetLocalPath();
    if (path is null) return;

    // PrimarySelection: リストで最後にフォーカスされたデータ
    if (ctx.PrimarySelection is { } data)
    {
        var writer = FormatRegistry.CreateWriter(path);
        if (writer != null) data.SaveAs(path, writer);
    }
}
```

### 6.4 登録方法

`IMatrixPlotterPlugin` と同じパターンです。

```csharp
// 直接登録
MxPlotAppPluginRegistry.AddPlugin(new BatchCsvExportPlugin());

// ディレクトリスキャン（MxPlot.App が起動時に、すべての Add-on ルートに対して行う）
MxPlotAppPluginRegistry.LoadFromDirectory(
    Path.Combine(AppContext.BaseDirectory, "plugins"));
```

MxPlot.App は起動時にプラグインを自動的に読み込みます。MxPlot.App をそのまま使う場合、
プラグイン DLL を Add-on ルートの `plugins/` フォルダに置くだけで動作し、他に何もする必要はありません（9 節）。
直接登録（`AddPlugin`）は、MxPlot.App を使わず `MatrixPlotter`/`MxPlot.UI.Avalonia` を組み込んだ
自前のホストアプリを作る場合や、プラグインを別 DLL ではなくホストに直接コンパイルして組み込む場合に使います。

---

## 7. 1 DLL に複数の拡張を混在させる

1 つの DLL に複数の拡張タイプを含めることができます。
各 Registry はそれぞれ自分のインターフェイスを持つ型だけを選んで登録するため、
混在しても問題ありません。MxPlot.App は `plugins/` フォルダのすべての DLL を、これらすべて
（ファイルフォーマット、MatrixPlotter のプラグイン、エクスポート用プラグイン、Feature、MxPlot.App プラグイン）の
対象として読み込むので、混在した DLL は、名前を問わず、そこに置くだけで動作します。

```csharp
// 1 つの DLL に複数含めた例
// MxPlot.Extensions.MyCompanyTools.dll

// ① ファイルフォーマット（自動登録）
public class MyPropFormat : IMatrixDataReader { ... }

// ② MatrixPlotter プラグイン
public class MyAnalysisPlugin : IMatrixPlotterPlugin { ... }

// ③ MxPlot.App プラグイン
public class MyBatchPlugin : IMxPlotAppPlugin { ... }

// ④ MatrixPlotter Feature
public class MyViewerFeature : IMatrixPlotterFeature { ... }
```

---

## 8. 現状の制限と将来の拡張ポイント

### 現状できないこと

以下は現時点では**意図的に公開していない**機能です。
将来、具体的な需要が生じた時点で安全な抽象インターフェイスとして追加する予定です。

| 機能 | 説明 | 対応方針 |
|---|---|---|
| MxView オーバーレイの追加 | Plugin から描画オブジェクトを MxView に追加 | `IMatrixPlotterViewContext` を将来追加 |
| クロスヘア移動イベントの購読 | クロスヘア位置変化をプラグインがフック | 同上 |
| データの差し替え（Volume 操作） | Plugin が MatrixPlotter の表示データを入れ替え | `IMatrixPlotterVolumeContext` を将来追加 |
| MxView の動作フック | ポインタイベント・キーイベントの横取り | 慎重に検討中（ImageJ 方式は採用しない） |

### 設計原則

MxPlot のプラグイン API は「**許可リスト型コンテキスト**」の原則に従います。
プラグインに渡すのは context で、`MatrixPlotter` や `MxView` のオブジェクトではありません。
プラグイン向けの拡張は、薄い抽象インターフェイス（`IMatrixPlotterViewContext` 等）として追加します。
ウィンドウそのものが必要な機能強化は、Feature（5 節）です。

理由：
- プラグインが UI を壊せないようにする
- MxPlot.UI.Avalonia / WinForms 両方で同じプラグイン DLL が動くようにする
- MxPlot の内部リファクタリングでプラグインが壊れないようにする

---

## 9. 配置まとめ

### Add-on ルート

MxPlot.App は、すべての *Add-on ルート* から、近いものの順に Add-on を読み込みます。
どのルートも、中の構成は同じです。

| 種別 | ルート内の場所 | 命名 |
|---|---|---|
| ファイルフォーマット拡張 | ルート直下、または `plugins/` フォルダ | ルートでは `MxPlot.Extensions.{Name}.dll`、`plugins/` では任意の名前 |
| プラグイン（MatrixPlotter / MxPlot.App）と Feature | `plugins/` フォルダ | 任意（`*.dll`） |
| カスタム LUT | `LUTs/` フォルダ | `*.mlut`（ファイル形式は[カスタム LUT](./MxPlotUIAvalonia_Overview_ja.md#カスタム-lut)） |

| ルート | 場所 |
|---|---|
| アプリのフォルダ | `MxPlot.App.exe` の隣（macOS ではバンドル内の `Contents/MacOS`） |
| ユーザーごとのフォルダ | macOS のみ: `~/Library/Application Support/MxPlot`。macOS での Add-on の置き場所はここです。アプリのバンドルは読み取り専用の扱いで（変更すると署名が壊れ、Finder から見えず、更新のたびに置き換わります）、この場所はアプリをどこに置いても変わりません |
| `MxPlot.app` を置いたフォルダ | macOS のみ: おまけの機能で、推奨しません。フォルダは人によって違い、ダウンロードしたままの場所で実行すると、読み取り専用の別の場所にコピーされて実行され（translocation）、隣のフォルダが見えないことがあります |

**Tools → Open Add-ons Folder** は、使うフォルダを開きます。Windows ではアプリのフォルダ、macOS では
ユーザーごとのフォルダです（無ければ作成します。その中には何も作りません）。フォルダ名の大文字小文字は
区別しません。Add-on は起動時に読み込まれるので、追加したら MxPlot.App を再起動してください。

同じアセンブリが複数のルートにある場合は、近いルートのものが優先されます。アプリ自身が同梱している DLL の
コピー（たとえばプラグインのビルド出力に混ざった共有ライブラリ）は、無視されます。

```
[アプリ実行ディレクトリ]                      （Windows）
│
├─ MxPlot.App.exe                         ← アプリ本体
├─ MxPlot.Core.dll
├─ MxPlot.UI.Avalonia.dll
├─ MxPlot.App.dll
│
├─ MxPlot.Extensions.OmeTiff.dll          ← FormatRegistry が自動スキャン
├─ MxPlot.Extensions.Hdf5.dll             ← 同上
├─ MxPlot.Extensions.MyPropFormat.dll     ← 同上（命名規約を守れば自動）
│
├─ plugins/                               ← MxPlot.App が起動時に自動スキャン
│  ├─ MyCompany.MxPlotPlugin.GaussianFit.dll
│  └─ MyCompany.MxPlotAppPlugin.BatchExport.dll
└─ LUTs/
   └─ MyPalette.mlut

~/Library/Application Support/MxPlot/         （macOS、構成は同じ）
├─ MxPlot.Extensions.MyPropFormat.dll
├─ plugins/
│  └─ MyCompany.MxPlotPlugin.GaussianFit.dll
└─ LUTs/
   └─ MyPalette.mlut
```

### 命名規約まとめ

| 種別 | 規約 | 自動検出 |
|---|---|---|
| ファイルフォーマット DLL | ルートでは `MxPlot.Extensions.{Name}.dll`、`plugins/` では任意の名前 | ✅ Add-on ルート直下（`FormatRegistry` が自動スキャン）、または `plugins/` フォルダ |
| MatrixPlotter プラグイン DLL | 任意（`*.dll`） | ✅ Add-on ルートの `plugins/` を MxPlot.App が起動時に自動スキャン |
| MatrixPlotter Feature DLL | 任意（`*.dll`） | ✅ 同上 |
| MxPlot.App プラグイン DLL | 任意（`*.dll`） | ✅ 同上 |

`LoadFromDirectory()` と `LoadFromAssembly()` は汎用 API で、`plugins/` に固定されているわけではありません。
MxPlot.App が、起動時に各 Add-on ルートの `plugins/` に対して呼んでいるだけなので、MxPlot.App をそのまま
使う場合はこのフォルダに置くだけで自動検出されます（詳しくは 4.4 / 6.4 節）。独自にスキャンするホストは、
`AddOnFolders`（`MxPlot.UI.Avalonia.AddOns`）で同じルートを取得できます。
