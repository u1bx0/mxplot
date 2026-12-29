using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace MxPlot.UI.Avalonia.Analysis
{
    /// <summary>How the X position of a half-maximum crossing is taken from the two samples around it.</summary>
    public enum PeakWidthInterpolation
    {
        /// <summary>Linear interpolation between the two samples.</summary>
        Linear,
        /// <summary>The sample whose value is closer to the half level.</summary>
        Nearest,
    }

    /// <summary>The value the peak height is measured from.</summary>
    public enum PeakWidthBaseline
    {
        /// <summary>The smallest value in the searched range.</summary>
        RangeMinimum,
        /// <summary>Zero.</summary>
        Zero,
    }

    /// <summary>Full width at half maximum of the highest point of a profile.</summary>
    public static class PeakWidth
    {
        /// <summary>The fewest points that can hold a peak with a crossing on both sides.</summary>
        public const int MinimumPoints = 3;

        public sealed record Result(
            double PeakX, double PeakY, double Baseline, double Level, double Left, double Right)
        {
            public double Width => Right - Left;

            public string FormatInfo()
            {
                static string F(double v) => v.ToString("G6", CultureInfo.InvariantCulture);
                return string.Join('\n',
                    $"Width      {F(Width)}",
                    $"Left       {F(Left)}",
                    $"Right      {F(Right)}",
                    $"Peak X     {F(PeakX)}",
                    $"Peak value {F(PeakY)}",
                    $"Baseline   {F(Baseline)}",
                    $"Half level {F(Level)}");
            }
        }

        /// <summary>
        /// Takes the highest of <paramref name="points"/> as the peak and walks outwards from it to the
        /// first sample at or below the half level on each side. Non-finite points are skipped, and the
        /// points may come in any X order.
        /// </summary>
        /// <returns>
        /// <c>false</c> with the reason in <paramref name="error"/> when there is no width to report.
        /// </returns>
        public static bool TryMeasure(
            IEnumerable<(double X, double Y)> points,
            PeakWidthInterpolation interpolation,
            PeakWidthBaseline baseline,
            out Result? result,
            out string error)
        {
            ArgumentNullException.ThrowIfNull(points);
            result = null;
            error = "";

            var pts = points.Where(p => double.IsFinite(p.X) && double.IsFinite(p.Y)).OrderBy(p => p.X).ToArray();
            if (pts.Length < MinimumPoints)
            {
                error = $"The range holds {pts.Length} point(s); at least {MinimumPoints} are needed.";
                return false;
            }

            int peak = 0;
            double min = pts[0].Y;
            for (int i = 1; i < pts.Length; i++)
            {
                if (pts[i].Y > pts[peak].Y) peak = i;
                if (pts[i].Y < min) min = pts[i].Y;
            }

            double peakY = pts[peak].Y;
            double floor = baseline == PeakWidthBaseline.Zero ? 0.0 : min;
            if (!(peakY > floor))
            {
                error = "The peak does not rise above the baseline.";
                return false;
            }
            double level = floor + (peakY - floor) / 2;

            int left = peak - 1;
            while (left >= 0 && pts[left].Y > level) left--;
            int right = peak + 1;
            while (right < pts.Length && pts[right].Y > level) right++;

            bool noLeft = left < 0, noRight = right >= pts.Length;
            if (noLeft || noRight)
            {
                string side = noLeft && noRight ? "either side" : noLeft ? "the left side" : "the right side";
                error = $"No half-maximum point on {side}.";
                return false;
            }

            double Cross((double X, double Y) outer, (double X, double Y) inner)
            {
                // outer.Y <= level < inner.Y, so the two values differ.
                double t = (level - outer.Y) / (inner.Y - outer.Y);
                if (interpolation == PeakWidthInterpolation.Nearest)
                    return t <= 0.5 ? outer.X : inner.X;
                return outer.X + t * (inner.X - outer.X);
            }

            result = new Result(pts[peak].X, peakY, floor, level,
                Cross(pts[left], pts[left + 1]), Cross(pts[right], pts[right - 1]));
            return true;
        }
    }
}
