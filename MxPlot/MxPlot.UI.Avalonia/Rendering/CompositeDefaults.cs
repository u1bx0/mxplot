using System;

namespace MxPlot.UI.Avalonia.Rendering
{
    /// <summary>What the channels of a Composite display get when the data does not say.</summary>
    public static class CompositeDefaults
    {
        // Fluorescence-microscopy-conventional channel colors, ordered so that the channels a
        // dataset is most likely to have are the furthest apart in hue (most datasets have 2-4):
        //   1-2ch  Green + Magenta  -- 180° apart, the maximum possible, and the standard
        //          colour-blind-safe substitute for the red/green pair.
        //   1-3ch  + Cyan           -- the common green/magenta/cyan publication trio.
        //   1-4ch  + Yellow         -- every pair still >= 60° apart.
        // Pure primaries only: additive compositing relies on them, so desaturated tints would
        // bleed across channels (same constraint as the clipboard RGB loader).
        // Beyond this length, colors continue via even hue rotation.
        private static readonly int[] FluorescenceDefaultColors =
        {
            unchecked((int)0xFF00FF00), // Green    120°
            unchecked((int)0xFFFF00FF), // Magenta  300°
            unchecked((int)0xFF00FFFF), // Cyan     180°
            unchecked((int)0xFFFFFF00), // Yellow    60°
            unchecked((int)0xFFFF0000), // Red        0°
            unchecked((int)0xFF0000FF), // Blue     240°
            unchecked((int)0xFFFF8000), // Orange    30°
            unchecked((int)0xFF8000FF), // Violet   270°
        };

        /// <summary>The ARGB colors given to the channels of data that has no colors of its own.</summary>
        /// <param name="channelCount">The number of channels.</param>
        /// <param name="valueType">The element type of the data; three byte channels are red, green and blue.</param>
        public static int[] CreateColors(int channelCount, Type valueType)
        {
            // byte + 3 channels reads as a classic RGB color image far more often than
            // a 3-color fluorescence composite, so it gets the conventional RGB triplet.
            if (valueType == typeof(byte) && channelCount == 3)
            {
                return new[]
                {
                    unchecked((int)0xFFFF0000), // Red
                    unchecked((int)0xFF00FF00), // Green
                    unchecked((int)0xFF0000FF), // Blue
                };
            }

            var colors = new int[channelCount];
            for (int i = 0; i < channelCount; i++)
            {
                colors[i] = i < FluorescenceDefaultColors.Length
                    ? FluorescenceDefaultColors[i]
                    : HsvToArgb(360.0 * i / channelCount);
            }
            return colors;
        }

        /// <summary>
        /// The prefix of the 0-based channel names of an axis without tags (e.g. "Ch0", "Ch1"); axes without a
        /// dedicated prefix use their own name (e.g. "FOV0").
        /// </summary>
        public static string ChannelNamePrefix(string axisName) => axisName switch
        {
            "Channel" => "Ch",
            "Z" => "Z",
            "Time" => "T",
            _ => axisName,
        };

        private static int HsvToArgb(double hueDegrees)
        {
            double h = hueDegrees / 60.0;
            int hi = (int)Math.Floor(h) % 6;
            double f = h - Math.Floor(h);
            byte v = 255;
            byte p = 0;
            byte q = (byte)(255 * (1 - f));
            byte t = (byte)(255 * f);
            (byte r, byte g, byte b) = hi switch
            {
                0 => (v, t, p),
                1 => (q, v, p),
                2 => (p, v, t),
                3 => (p, q, v),
                4 => (t, p, v),
                _ => (v, p, q),
            };
            return unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
        }
    }
}
