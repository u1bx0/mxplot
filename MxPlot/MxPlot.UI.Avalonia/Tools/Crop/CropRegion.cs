using System;

namespace MxPlot.UI.Avalonia.Tools
{
    /// <summary>What a crop cuts: the XY area, a range of the depth axis, or both.</summary>
    public enum CropMode { XY, Substack, Volume }

    /// <summary>
    /// A crop region in data indices: X and Y from the bottom-left pixel, Z along the depth axis.
    /// The Z range means something only while there is a depth axis to cut.
    /// </summary>
    internal readonly record struct CropRegion(int X, int Y, int Width, int Height, int ZStart = 0, int ZCount = 0)
    {
        /// <summary>Fits the XY area into data of the given size, keeping its size where possible.</summary>
        public CropRegion ClampXY(int xCount, int yCount)
        {
            int w = Math.Clamp(Width, 1, xCount);
            int h = Math.Clamp(Height, 1, yCount);
            return this with { X = Math.Clamp(X, 0, xCount - w), Y = Math.Clamp(Y, 0, yCount - h), Width = w, Height = h };
        }

        public bool IsFullXY(int xCount, int yCount) => X == 0 && Y == 0 && Width == xCount && Height == yCount;

        public bool IsFullZ(int zCount) => ZStart == 0 && ZCount == zCount;
    }

    /// <summary>
    /// ROI position and size in data pixel-index space (XIndex=0/YIndex=0 at bottom-left), shared between
    /// the window that starts a crop and the windows synced to it.
    /// </summary>
    internal readonly record struct CropRoiBounds(
        int X, int Y, int Width, int Height,
        string? ZAxisName = null,
        int ZStart = 0, int ZCount = -1,
        CropMode Mode = CropMode.XY,
        bool ReplaceData = false,
        bool ThisFrameOnly = false,
        int LeaderFrameIndex = 0);
}
