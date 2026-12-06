# Calculator and Formula Guide

**MxPlot.UI.Avalonia / MxPlot.App**

> Last Updated: 2026-12-04 (v0.8.0-dev3). Complex numbers and named values were added in v0.8.0; before that, results were always `double`.

A formula computes a new value for every pixel. It can use the pixel coordinates, the position along
the axes, and the data of one or more windows. A result is `double`, or `Complex` when the formula
gives a complex value (see [Complex Numbers](#complex-numbers)).

## Contents

1. [Calculator and Create Data](#calculator-and-create-data)
2. [Examples](#examples)
3. [Variables](#variables)
4. [Reading Data](#reading-data)
5. [Operators and Constants](#operators-and-constants)
6. [Named Values](#named-values)
7. [Functions](#functions)
8. [Complex Numbers](#complex-numbers)
9. [Values Outside the Data (NaN)](#values-outside-the-data-nan)
10. [Results That Follow Their Source](#results-that-follow-their-source)
11. [Using Create Data from a Host Application](#using-create-data-from-a-host-application)
12. [Notes and Limitations](#notes-and-limitations)

---

## Calculator and Create Data

| | Calculator | Create Data |
|---|---|---|
| Where | **Processing > Calculator…** in a `MatrixPlotter` | **Create Data…** in the MxPlot.App main menu |
| Data it reads | The window's own data, as `m1` | Any number of windows, as `m1`, `m2`, … (or none) |
| Grid and axes of the result | Those of the source | Those you define, or those of a reference window |

In both dialogs:

- **Live update** keeps the result following the data it is computed from.
- The **?** button opens a searchable list of operators and functions.
- The **Ctrl+Up / Ctrl+Down** keys (or the ▾ button) recall formulas applied earlier in the same session.
- An invalid formula tints the box and shows what is wrong.
- The formula box takes several lines: **Enter** applies, **Shift+Enter** breaks the line, and the box scrolls
  when the text is longer than it. In the Calculator, drag the grip under the box to change its height;
  double-click the grip to return to the usual height. In Create Data the box fills the height the window has
  left over, so resize the window to change it.

### Calculator

Enter a formula and press **Apply**. For multi-frame data, the whole stack is processed unless
**This frame only** is checked. `m1` can read any frame of the source in either case. **Replace data**
overwrites the window's data instead of opening a new window.

### Create Data

1. Optionally add reference windows with **+ Add Window…**. They are named `m1`, `m2`, … in order.
   In MxPlot.App, selecting windows before opening the dialog adds them as references.
2. Set the output grid. With references, the grid and axes come from the window chosen in **From:**,
   unless **Custom size / scale** is checked. Axes are added with **+ Z**, **+ Channel**, **+ Time**
   and **+ Other**.
3. Enter a formula and press **Create**. The button then becomes **Update**, which makes the same
   window again from the current formula, references and grid.

---

## Examples

`m1` is the window's own data in the Calculator, and the first reference in Create Data.
Coordinates (`x`, `y`, `r`) are in the physical units of the data.

### Values and normalization

| Purpose | Formula |
|---|---|
| Gain and offset | `m1 * 2.5 - 100` |
| Normalize each frame by its maximum | `m1 / m1.Max()` |
| Stretch each frame to 0–1 | `(m1 - m1.Min()) / (m1.Max() - m1.Min())` |
| Normalize a stack by one common maximum | `m1 / m1.MaxAll()` |
| Square root (negative values become 0) | `sqrt(max(m1, 0))` |
| Decibels relative to the frame maximum | `10 * log10(m1 / m1.Max())` |

### Thresholds and masks

| Purpose | Formula |
|---|---|
| Set values below a threshold to 0 | `m1 > 500 ? m1 : 0` |
| Binary image | `m1 > 500` |
| Mark masked pixels as missing (NaN) | `m1 > 500 ? m1 : 0.0 / 0.0` |
| Keep a disc of radius 5 around the origin | `m1 * circ(r / 5)` |
| Keep a disc centered at (2, -1) | `m1 * circ((x - 2) / 5, (y + 1) / 5)` |
| Smooth Gaussian window | `m1 * gauss(r, 10)` |

### Neighbors, other frames and shifts

| Purpose | Formula |
|---|---|
| Difference to the pixel on the right | `m1[ix + 1, iy] - m1` |
| Gradient magnitude (central differences, per pixel) | `hypot((m1[ix + 1, iy] - m1[ix - 1, iy]) / 2, (m1[ix, iy + 1] - m1[ix, iy - 1]) / 2)` |
| Mirror left and right (grid symmetric about x = 0) | `m1(-x, y)` |
| Shift by 0.5 units in x, interpolated | `m1(x - 0.5, y)` |
| Subtract the first time point (needs a Time axis) | `m1 - m1[ix, iy, it:0]` |
| Difference from the previous time point | `m1 - m1[ix, iy, it: it - 1]` |
| The same, with 0 for the first time point | `num(m1 - m1[ix, iy, it: it - 1])` |
| Ratio of two channels (needs a Channel axis) | `m1[ix, iy, ic:0] / m1[ix, iy, ic:1]` |
| Subtract frame number 0 | `m1 - m1[ix, iy, 0]` |

### Combining windows (Create Data)

| Purpose | Formula |
|---|---|
| Difference | `m1 - m2` |
| Flat-field correction (`m1` signal, `m2` flat, `m3` dark) | `(m1 - m3) / (m2 - m3)` |
| Difference of data on different grids | `m1(x, y) - m2(x, y)` |
| Overlay shifted data, ignoring missing parts | `sum(m1(x - 0.5, y), m2(x, y))` |

### Complex data (for example after an FFT)

Here `m1` is complex data. These formulas give a complex result unless they use `real`, `imag`, `abs`
or `arg`.

| Purpose | Formula |
|---|---|
| Low-pass filter: keep the frequencies within 20 of the origin | `m1 * (r <= 20)` |
| High-pass filter | `m1 * (r > 20)` |
| Band-pass filter with a smooth edge | `m1 * gauss(r - 30, 5)` |
| Linear phase ramp along x (a shift of the image once transformed back) | `m1 * exp(-i * tau * 3 * x)` |
| Magnitude | `abs(m1)` |
| Phase, from −π to π | `arg(m1)` |
| Real part / imaginary part | `real(m1)` / `imag(m1)` |
| Complex conjugate | `conj(m1)` |
| Intensity | `real(m1 * conj(m1))` |
| Turn real data into a phase factor | `exp(i * m1)` |
| Two real windows as one complex value | `m1 + i * m2` |

### Generating data (Create Data without references)

| Purpose | Formula |
|---|---|
| Product of sine and cosine | `sin(x) * cos(y)` |
| Gaussian spot of standard deviation 0.2 | `gauss2d(x, y, 0.2)` |
| Ring of radius 0.5 and width 0.05 | `ring(r, 0.5, 0.05)` |
| Fringes of period 0.25 | `1 + cos(tau * x / 0.25)` |
| Spiral phase of charge 3, from 0 to 2π | `mod(3 * atan2(y, x), tau)` |
| Wave moving outward (Time axis, 20 frames per period) | `cos(tau * (r / 0.5 - it / 20))` |
| Focused beam through focus (Z axis, Rayleigh length 1) | `gauss2d(x, y, 0.2 * sqrt(1 + z * z)) / (1 + z * z)` |
| Noisy test image | `poisson(100 * gauss2d(x, y, 0.3)) + randn(10, 2)` |
| Line-and-space surface, height 0.5, period 2, rounded edges | `0.5 * (1 - smoothstep(0.15, 0.35, abs(fract(x / 2) - 0.5))) + randn(0, 0.01)` |
| The same as a confocal Z stack (Z axis from -1 to 2.5) | See [Named Values](#named-values) |

---

## Variables

| Variable | Meaning |
|---|---|
| `ix`, `iy` | Pixel indices, from 0. `iy = 0` is the bottom row |
| `x`, `y` | Physical coordinates of the pixel |
| `r` | `sqrt(x*x + y*y)`, the distance from the origin of the coordinates |

Each axis of the data adds an index and a value:

| Axis name | Index | Value |
|---|---|---|
| `Z` | `iz` | `z` |
| `Channel` | `ic` | `c` |
| `Time` | `it` | `t` |
| Any other axis, in order | `ia1`, `ia2`, … | `a1`, `a2`, … |

The dialog lists the variables available for the current data. In the Calculator, they are the axes of
the window's data: when one frame is processed, they give its current position.

Variable and reference names are case-sensitive. Function names, constants and `Max` / `Min` are not.

---

## Reading Data

| Form | Gives |
|---|---|
| `m1` | The value at the pixel being computed (same as `m1[ix, iy]`) |
| `m1[ix, iy]` | The value at a pixel. Non-integer indices are rounded |
| `m1[ix, iy, frame]` | The value at a pixel of a frame, by frame number (from 0) |
| `m1[ix, iy, iz:2]` | The value at a pixel of the frame at position 2 of the Z axis |
| `m1(x, y)` | The value at a physical position, interpolated bilinearly |
| `m1(x, y, frame)` | The same, for a given frame. Axes can be named as above |
| `m1.Max()`, `m1.Min()` | Largest / smallest value of the frame being read |
| `m1.Max(frame)`, `m1.Min(frame)` | Largest / smallest value of a given frame |
| `m1.MaxAll()`, `m1.MinAll()` | Largest / smallest value over all frames |

- `m1` and `m1[ix, iy]` match pixels **by index**. Use `m1(x, y)` when the grids differ.
- Axes are named by their index variable (`iz`, `ic`, `it`, `ia1`, …), and several can be given:
  `m1[ix, iy, iz:2, it:0]`. Axes that are not named keep their position. The position is an expression,
  so `it: it - 1` is valid. A frame number and named axes cannot be combined.
- Which frame is read when none is given:
  - **Calculator**: the frame being processed.
  - **Create Data**: the frame being computed if the reference has as many frames as the result,
    otherwise the frame the reference window shows.
- `Complex` data is read as a complex value, whatever value mode its window shows. Take it apart with
  `real(m1)`, `imag(m1)`, `abs(m1)` or `arg(m1)`. `m1.Max()` and `m1.Min()` are of the magnitude.
  Positions and frames (`ix`, `x`, `frame`, …) must be real.
- Other structured data is read as a number, in the value mode the window shows.

---

## Operators and Constants

From lowest to highest precedence:

| Operators | Note |
|---|---|
| `a ? b : c` | `b` when `a` is true, else `c` |
| <code>&#124;&#124;</code> | |
| `&&` | |
| `==` `!=` `<` `<=` `>` `>=` | Give 1 or 0 |
| `+` `-` | |
| `*` `/` `%` | `%` keeps the sign of the left operand; see `mod` |
| `-` `+` `!` (unary) | |

Every value is a real or a complex number, and any non-zero value counts as true. Constants: `pi`,
`tau` (2π), `e`, `i` (the imaginary unit), `true`, `false`. A variable or reference called `i` takes
precedence over the constant. For a power write `pow(a, b)`; `^` is not accepted. A formula is written
in ASCII characters only.

---

## Named Values

A value that is used more than once, or that is easier to read on its own, can be given a name. The result
is written first; each part after a `;` defines a name:

```
gauss(z - 1.5 * S, 0.25) * (0.3 + 0.7 * S) * edge + randn(0, 0.02);
  u = abs(fract(x / 2) - 0.5);
  S = 1 - smoothstep(0.15, 0.35, u);
  edge = 1 - 0.8 * gauss(u - 0.25, 0.04)
```

This makes a confocal Z stack of a line-and-space surface (use Create Data with a Z axis from -1 to 2.5, in
steps of 0.08 or less). `u` is the distance from the center of a line, as a fraction of the period 2; `S` is
1 on a line and 0 in a space, with edges that are rounded over 0.2 of a period, so the surface is at
`1.5 * S`. The signal peaks in Z at the surface, with a width of 0.25 (`gauss(.., 0.25)`: the axial
resolution), is weaker in the spaces (`0.3 + 0.7 * S`), drops out at the side walls (`edge`), and has noise.

| | |
|---|---|
| Form | `result; name = expression; name = expression`. The result is one expression. A last `;` is optional |
| Order | A definition may use the names above it; the result may use all of them. A name used above its definition is an error that says so |
| Names | Letters, digits and `_`, not starting with a digit. Case-sensitive. A name is defined once, and cannot be a variable (`x`, `iz`), a reference (`m1`), a function (`sin`) or a constant (`pi`, `i`) |
| Types | A name has the type of its value, real or complex: `abs(S); S = x + i * m1` |
| Evaluation | Each definition is worked out once for each pixel, in order, before the result. `n - n; n = randn(0, 1)` is always 0 |
| Layout | Line breaks and spaces are free. In the formula box, Shift+Enter breaks the line |

Named values are values, not a programming language: an existing name cannot be assigned again, and there are
no function definitions, loops or scopes. Whatever needs more is written as one expression.

---

## Functions

| Group | Functions |
|---|---|
| Trigonometric | `sin` `cos` `tan` `asin` `acos` `atan` `atan2(y, x)` `sinh` `cosh` `tanh` |
| Exponential | `exp` `log` (natural) `log2` `log10` `sqrt` `pow(x, y)` `hypot(x, y)` |
| Rounding and range | `abs` `sign` `floor` `ceil` `round` (half away from zero) `min(a, b)` `max(a, b)` `clamp(x, min, max)` `fract` `mod(a, b)` |

### Complex

| Function | Gives |
|---|---|
| `real(z)` / `imag(z)` | The real / imaginary part of `z` |
| `abs(z)` | The magnitude of `z` |
| `arg(z)` | The phase of `z`, from −π to π |
| `conj(z)` | The complex conjugate of `z` |
| `exp(z)` | e to the power `z`. A phase factor of angle `a`: `exp(i * a)` |

### Shapes

| Function | Gives |
|---|---|
| `rect(x)` | 1 for \|x\| ≤ 0.5, otherwise 0 |
| `circ(r)` | 1 for \|r\| ≤ 1, otherwise 0 |
| `circ(x, y)` | 1 for x² + y² ≤ 1, otherwise 0 |
| `tri(x)` | 1 − \|x\| for \|x\| < 1, otherwise 0 |
| `sinc(x)` | sin(πx) / (πx), 1 at 0 |
| `ring(r, radius, width)` | 1 where `r` is within `width/2` of `radius`, otherwise 0 |
| `gauss(x, sigma)` | exp(−x² / 2σ²) |
| `gauss2d(x, y, sigma)` | exp(−(x² + y²) / 2σ²) |

### Utilities

| Function | Gives |
|---|---|
| `step(edge, x)` | 0 for `x < edge`, otherwise 1 |
| `smoothstep(edge0, edge1, x)` | A smooth rise from 0 to 1 between the edges |
| `lerp(a, b, t)` | `a + (b - a) * t` |
| `sum(a, b, ...)` | Sum of two or more values, ignoring NaN; NaN only when all are NaN |
| `num(v)` / `num(v, a)` | `v`, or 0 / `a` when `v` is NaN |

### Random

| Function | Gives |
|---|---|
| `rand()` / `rand(min, max)` | Uniform random number |
| `randn()` / `randn(mean, sigma)` | Normal random number |
| `poisson(lambda)` | Random count with mean `lambda` |
| `salt(p)` | 1 with probability `p`, otherwise 0 |
| `noise(x, y)` | Smooth noise from 0 to 1; the same position always gives the same value |

Random values other than `noise` are new at every evaluation, including every update of a result that
follows its source.

---

## Complex Numbers

A value in a formula is real or complex, and the type of the result follows from the formula:

| Formula | `m1` is | Result |
|---|---|---|
| `m1 * 2 + sin(x)` | real data | `double` |
| `m1 * (r <= 20)` | complex data | `Complex` |
| `abs(m1)`, `real(m1)`, `arg(m1)` | complex data | `double` |
| `m1 * exp(i * x)` | real data | `Complex` |

- A number is promoted to complex where it meets a complex value, so `m1 * (r <= 20)` is a complex
  value times a real mask and keeps the phase of `m1`.
- `+ - * /`, unary `-`, `==`, `!=`, `!`, `&&`, `||` and `? :` work on complex values. A complex
  value is true when it is not zero, and two values are equal when both parts are.
- `<`, `<=`, `>`, `>=` and `%` need real values. Compare `abs(z)`, `real(z)`, `imag(z)` or `arg(z)`
  instead.
- A function that has a complex form (`real` `imag` `abs` `arg` `conj` `exp`) takes a complex
  argument. Any other function (`sin`, `sqrt`, `floor`, `max`, …) needs real arguments and a complex
  one is rejected with a message; take the value apart first, as in `sqrt(abs(m1))`. More functions can be
  given a complex form where they are wanted.
- `m1(x, y)` interpolates the real and the imaginary part separately.
- The dialog of the Calculator shows **Result type** under the formula when the data or the formula is
  complex. The type is fixed when the formula is applied; a result that follows its source stays the
  type its formula gave, also after **Edit Formula…**. When it is changed from real to complex or the
  other way, the window is given new data of that type.
- In Create Data, a reference window with complex data is read as complex in the same way, and a real
  and a complex window can be combined (`m1 + i * m2`). **Update** writes into the data of the window
  in place only for a real result; a complex result replaces the data of the window.

---

## Values Outside the Data (NaN)

A read outside the data, or of a frame that does not exist, gives NaN, and NaN passes through
arithmetic. Use `num(v)` or `num(v, a)` to replace it, or `sum(...)` to add only the values present.

```
num(m1[ix + 10, iy]) + m2
```

NaN is not equal to itself, so `v != v` tests for it. As a condition, NaN is non-zero and therefore
counts as true.

---

## Results That Follow Their Source

### Live update (Calculator)

The result window follows the current frame of its source and is recomputed when the source is
refreshed. For multi-frame data, check **This frame only** to enable it. The formula of such a window
can be changed later with **Data > View > Edit Formula…**.

### Live update (Create Data)

The result is one frame, computed from the frame each reference shows. It is recomputed when a
reference is redrawn, changes its frame or value mode, or has its data replaced.

- In MxPlot.App the result is marked **fx** in the window list, its inputs are tinted while it is
  selected, and **Edit Formula…** in its context menu changes the formula. The references and the grid stay as they are.
- The result stops following when it or a reference is closed, and stays as an ordinary window.
- A result can be a reference of another result, but cannot depend on itself.
- If a reference changes size, the result keeps its grid; pixels the reference does not reach are NaN.

---

## Using Create Data from a Host Application

`CreateDataDialog` is part of `MxPlot.UI.Avalonia`. The host supplies the windows that can be
referenced.

```csharp
using MxPlot.UI.Avalonia.Views;

var plotters = new List<MatrixPlotter>(); // the windows your application keeps track of

var dialog = CreateDataDialog.Show(owner: null, candidates: () => plotters);
dialog.LiveCalculationStarted += calc =>
{
    // calc.Result follows calc.Inputs until calc.Ended is raised.
};
```

Call it on the UI thread.

---

## Notes and Limitations

- Results are `double`, or `Complex` when the formula gives a complex value. The size of a new result is
  its pixel count × 8 bytes, or × 16 for a complex result.
- Complex data is no longer read in the value mode of its window. A formula written for the old reading
  of complex data (`m1` as its magnitude, phase, …) needs `abs(m1)`, `arg(m1)`, `real(m1)` or `imag(m1)`.
- For Virtual data, `MaxAll()` and `MinAll()` count only the frames whose range is already known.
- `m1(x, y)` interpolates within one frame; there is no interpolation along other axes.
- The formula history is kept only while the application is running. A formula of several lines is kept as
  written, and the list shows it on one line.
