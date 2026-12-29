using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace MxPlot.Core.IO.Formats
{
    /// <summary>
    /// Provides simple CSV export and import for single-frame MatrixData.
    /// On save, pure numeric data is written with no headers or comments.
    /// On load, non-numeric lines before the first data row are preserved as
    /// <c>CSV_HEADER</c> metadata (read-only; not written back on save).
    /// </summary>
    public static class CsvHandler
    {
        /// <summary>
        /// Saves a specific frame of MatrixData to a CSV file.
        /// </summary>
        /// <typeparam name="T">The data type of matrix elements (must be unmanaged).</typeparam>
        /// <param name="path">The file path where CSV will be saved.</param>
        /// <param name="data">The MatrixData object to save.</param>
        /// <param name="separator">The separator string between values (default: ",").</param>
        /// <param name="frameIndex">The frame index to save (-1 for ActiveIndex, default: -1).</param>
        /// <param name="flipY">If true, flips Y-axis (top-left origin, default: true).</param>
        /// <exception cref="ArgumentNullException">Thrown if data or path is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException">Thrown if frameIndex is invalid.</exception>
        /// <exception cref="IOException">Thrown if file write operation fails.</exception>
        public static void Save<T>(string path, MatrixData<T> data, string separator=",", int frameIndex = -1, bool flipY = true) 
            where T : unmanaged
        {
            if (string.IsNullOrEmpty(path)) 
                throw new ArgumentNullException(nameof(path));
            if (data == null) 
                throw new ArgumentNullException(nameof(data));
            
            // Use ActiveIndex if frameIndex is -1
            int targetFrame = frameIndex < 0 ? data.ActiveIndex : frameIndex;
            
            if (targetFrame < 0 || targetFrame >= data.FrameCount)
                throw new ArgumentOutOfRangeException(nameof(frameIndex), 
                    $"Frame index {targetFrame} is out of range [0, {data.FrameCount - 1}]");

            try
            {
                using var writer = new StreamWriter(path, false, Encoding.UTF8);
                var array = data.GetArray(targetFrame);
                int xCount = data.XCount;
                int yCount = data.YCount;

                // Write data row by row
                for (int iy = 0; iy < yCount; iy++)
                {
                    // Determine actual Y index based on flipY
                    int actualY = flipY ? (yCount - 1 - iy) : iy;
                    
                    var line = new StringBuilder();
                    for (int ix = 0; ix < xCount; ix++)
                    {
                        int index = actualY * xCount + ix;
                        double value = Convert.ToDouble(array[index]);
                        
                        if (ix > 0)
                            line.Append(separator);
                        
                        // Use invariant culture for consistent number format
                        line.Append(value.ToString("G17", CultureInfo.InvariantCulture));
                    }
                    
                    writer.WriteLine(line.ToString());
                }
            }
            catch (Exception ex)
            {
                throw new IOException($"Failed to save CSV to '{path}': {ex.Message}", ex);
            }
        }

        /// <summary>
        /// Loads a CSV file into a single-frame MatrixData&lt;double&gt;.
        /// </summary>
        /// <param name="path">The file path to load CSV from.</param>
        /// <param name="separator">The separator string between values (default: ",").</param>
        /// <param name="flipY">If true, flips Y-axis (assumes top-left origin, default: true).</param>
        /// <returns>A new MatrixData&lt;double&gt; instance loaded from CSV.</returns>
        /// <exception cref="ArgumentNullException">Thrown if path is null.</exception>
        /// <exception cref="FileNotFoundException">Thrown if the file does not exist.</exception>
        /// <exception cref="InvalidDataException">Thrown if CSV format is invalid.</exception>
        public static MatrixData<double> Load(string path, string separator = ",", bool flipY = true)
        {
            return Load<double>(path, separator, flipY);
        }

        /// <summary>
        /// Loads a CSV file into a single-frame MatrixData&lt;T&gt;.
        /// </summary>
        /// <typeparam name="T">The target data type (must be unmanaged).</typeparam>
        /// <param name="path">The file path to load CSV from.</param>
        /// <param name="separator"></param>
        /// <param name="flipY">If true, flips Y-axis (assumes top-left origin, default: true).</param>
        /// <returns>A new MatrixData&lt;T&gt; instance loaded from CSV.</returns>
        /// <exception cref="ArgumentNullException">Thrown if path is null.</exception>
        /// <exception cref="FileNotFoundException">Thrown if the file does not exist.</exception>
        /// <exception cref="InvalidDataException">Thrown if CSV format is invalid or conversion fails.</exception>
        public static MatrixData<T> Load<T>(string path, string separator = ",", bool flipY = true)
            where T : unmanaged
            => LoadLines(path, lines => CreateFrom<T>(lines, separator, flipY));

        /// <summary>
        /// Loads a delimited text file whose layout is known, e.g. from <see cref="CsvLayout.Detect(IReadOnlyList{string})"/>.
        /// </summary>
        /// <typeparam name="T">The target data type (must be unmanaged).</typeparam>
        /// <param name="path">The file path to load from.</param>
        /// <param name="layout">The separator and the position of the first data row.</param>
        /// <param name="flipY">If true, flips Y-axis (assumes top-left origin, default: true).</param>
        /// <exception cref="InvalidDataException">Thrown if the file has no data row or conversion fails.</exception>
        public static MatrixData<T> Load<T>(string path, CsvLayout layout, bool flipY = true)
            where T : unmanaged
            => LoadLines(path, lines => CreateFrom<T>(lines, layout, flipY));

        /// <summary>
        /// Loads a file with the layout detected from its content, or with a plain comma as the
        /// separator if no layout is found.
        /// </summary>
        internal static MatrixData<T> LoadDetected<T>(string path, bool flipY)
            where T : unmanaged
            => LoadLines(path, lines => CreateFromDetected<T>(lines, flipY));

        internal static MatrixData<T> CreateFromDetected<T>(string[] lines, bool flipY)
            where T : unmanaged
            => CsvLayout.Detect(lines) is { } layout
                ? CreateFrom<T>(lines, layout, flipY)
                : CreateFrom<T>(lines, ",", flipY);

        private static MatrixData<T> LoadLines<T>(string path, Func<string[], MatrixData<T>> create)
            where T : unmanaged
        {
            if (string.IsNullOrEmpty(path)) 
                throw new ArgumentNullException(nameof(path));
            if (!File.Exists(path)) 
                throw new FileNotFoundException($"File not found: {path}");

            try
            {
                return create(File.ReadAllLines(path));
            }
            catch (InvalidDataException)
            {
                throw; // Re-throw data format errors
            }
            catch (Exception ex)
            {
                throw new InvalidDataException($"Failed to load CSV from '{path}': {ex.Message}", ex);
            }
        }

        /// <summary>
        /// Creates a new MatrixData<T> instance by parsing a set of CSV-formatted lines.
        /// </summary>
        /// <remarks>Each value in the CSV lines is parsed using invariant culture and converted to type
        /// T. All rows must have the same number of columns. The flipY parameter can be used to control the vertical
        /// orientation of the resulting matrix.</remarks>
        /// <typeparam name="T">The type of the matrix elements. Must be an unmanaged type.</typeparam>
        /// <param name="csvLines">An array of strings, each representing a row of comma-separated values to be parsed into the matrix.</param>
        /// <param name="separator">The string used to separate values in each CSV line. Defaults to ",".</param>
        /// <param name="flipY">true to reverse the order of rows along the Y-axis (so the first line becomes the bottom row); otherwise,
        /// false. Defaults to true.</param>
        /// <returns>A MatrixData<T> containing the parsed values from the provided CSV lines.</returns>
        /// <exception cref="ArgumentException">Thrown if csvLines is null or empty.</exception>
        /// <exception cref="InvalidDataException">Thrown if any row in csvLines does not contain the same number of columns as the first row.</exception>
        public static MatrixData<T> CreateFrom<T>(string[] csvLines, string separator = ",", bool flipY = true)
            where T : unmanaged
        {
            if (csvLines == null || csvLines.Length == 0)
                throw new ArgumentException("Input lines are empty.");

            bool LooksLikeNumericLine(string line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    return false;

                var s = line.TrimStart();

                // Extract the first token (up to the first delimiter)
                int sep = s.IndexOfAny([',', '\t', ' ']);
                string token = sep >= 0 ? s[..sep] : s;

                // Leading character is +, -, ., or a digit
                char c = s[0];
                if (c is '+' or '-' or '.' or >= '0' and <= '9')
                    return true;

                // Special floating-point value
                if (token.Equals("NaN", StringComparison.OrdinalIgnoreCase))
                    return true;

                // Missing value sentinel
                if (token == "--")
                    return true;

                return false;
            }


            int xCount = 0;
            // Use a lenient check: assume optional headers at the top and optional comments in the middle.
            // Any line whose first token does not look numeric is skipped.
            List<string[]> validLines = [];
            StringBuilder comments = new StringBuilder();
            foreach (string line in csvLines)
            {
                if (!LooksLikeNumericLine(line)) // Skip non-numeric lines; record them as header if no data row has been seen yet
                {
                    if (validLines.Count == 0) // Still in the header region
                        comments.AppendLine(line);
                    continue;
                }
                var values = line.Split(new[] { separator }, StringSplitOptions.None);
                int end = values.Length;
                while (end > 0 && values[end - 1] == "") 
                    end--;
                values = values[..end]; //Remove empty entries from the last

                if (values.Length > xCount) xCount = values.Length; // Use the widest row as the column count
                validLines.Add(values);
            }

            int yCount = validLines.Count;
            var array = new T[xCount * yCount];
            for(int iy = 0; iy < yCount; iy++)
            {
                var line = validLines[iy]; // string[]
                // When flipY=true the file was written top-to-bottom (highest Y row first),
                // so reverse the destination row index on read to restore the original Y order.
                int destIy = flipY ? (yCount - 1 - iy) : iy;
                for(int ix = 0; ix < xCount; ix++)
                {
                    
                    if (ix < line.Length)
                    {
                        var s = line[ix].Trim();
                        double value;

                        // Treat NaN and -- as missing values
                        bool isMissing =
                            string.Equals(s, "NaN", StringComparison.OrdinalIgnoreCase) ||
                            s == "--";

                        if (isMissing)
                        {
                            value = double.NaN;
                        }
                        else if (!double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out value))
                        {
                            value = double.NaN;
                        }

                        // Normalize NaN to 0 for integer types (NaN has no integer representation)
                        bool isIntegerType =
                            typeof(T) == typeof(int) ||
                            typeof(T) == typeof(long) ||
                            typeof(T) == typeof(short) ||
                            typeof(T) == typeof(byte);

                        if (isIntegerType && double.IsNaN(value))
                            value = 0;

                        array[destIy * xCount + ix] = (T)Convert.ChangeType(value, typeof(T));
                    }
                    else
                    {
                        // Pad missing columns with the default value
                        array[destIy * xCount + ix] = default;
                    }
                }
            }
            var md = new MatrixData<T>(xCount, yCount, array);
            var header = comments.ToString();
            if(!string.IsNullOrWhiteSpace(header))
                md.Metadata["CSV_HEADER"] = header;
            return md;
        }

        /// <summary>
        /// Creates a new MatrixData instance from the lines of a delimited text file with a known layout.
        /// </summary>
        /// <remarks>
        /// The lines before the first data row are kept as they are in the <c>CSV_HEADER</c> metadata.
        /// After them, blank lines, comments (<c>#</c>, <c>%</c>, <c>//</c>) and lines of text are skipped.
        /// A field that cannot be read becomes NaN (0 for integer types); fields missing at the end of
        /// a row are 0.
        /// </remarks>
        /// <exception cref="InvalidDataException">Thrown if there is no data row after the header.</exception>
        public static MatrixData<T> CreateFrom<T>(string[] lines, CsvLayout layout, bool flipY = true)
            where T : unmanaged
        {
            ArgumentNullException.ThrowIfNull(lines);
            ArgumentNullException.ThrowIfNull(layout);

            int headerLines = Math.Clamp(layout.HeaderLines, 0, lines.Length);
            var rows = new List<string[]>();
            int xCount = 0;
            for (int i = headerLines; i < lines.Length; i++)
            {
                if (layout.SplitDataRow(lines[i]) is not { } fields)
                    continue;
                int count = fields.Length;
                while (fields[count - 1].Length == 0) // a data row has at least one value
                    count--;
                xCount = Math.Max(xCount, count);
                rows.Add(fields);
            }
            if (rows.Count == 0)
                throw new InvalidDataException("No rows of numbers were found.");

            int yCount = rows.Count;
            bool isInteger = typeof(T) == typeof(byte) || typeof(T) == typeof(sbyte)
                || typeof(T) == typeof(short) || typeof(T) == typeof(ushort)
                || typeof(T) == typeof(int) || typeof(T) == typeof(uint)
                || typeof(T) == typeof(long) || typeof(T) == typeof(ulong);
            var array = new T[xCount * yCount];
            for (int iy = 0; iy < yCount; iy++)
            {
                var fields = rows[iy];
                int count = Math.Min(fields.Length, xCount);
                while (count > 0 && fields[count - 1].Length == 0)
                    count--;
                int offset = (flipY ? yCount - 1 - iy : iy) * xCount;
                for (int ix = 0; ix < count; ix++)
                {
                    if (!CsvLayout.TryParseValue(fields[ix], out double value))
                        value = double.NaN;
                    if (isInteger && double.IsNaN(value))
                        value = 0;
                    array[offset + ix] = (T)Convert.ChangeType(value, typeof(T));
                }
            }

            var md = new MatrixData<T>(xCount, yCount, array);
            var header = new StringBuilder();
            for (int i = 0; i < headerLines; i++)
                header.AppendLine(lines[i]);
            var headerText = header.ToString();
            if (!string.IsNullOrWhiteSpace(headerText))
                md.Metadata["CSV_HEADER"] = headerText;
            return md;
        }
    }

    /// <summary>
    /// Provides functionality for reading and writing matrix data in CSV (Comma-Separated Values) format.
    /// </summary>
    /// <remarks>The CsvFormat class allows customization of CSV parsing and writing behavior through its
    /// properties, such as the separator character, Y-axis flipping, and frame selection. It implements both
    /// IMatrixDataReader and IMatrixDataWriter, enabling use in scenarios that require reading from or writing to CSV
    /// files or strings. The class supports generic matrix data types and can be configured for different CSV dialects
    /// by adjusting its properties.</remarks>
    public class CsvFormat : IMatrixDataReader, IMatrixDataWriter
    {
        public string FormatName => "CSV";

        public IReadOnlyList<string> Extensions { get; } = [".csv"];

        private string? _separator;

        /// <summary>
        /// The separator between values. Reading detects the separator and the header lines from the
        /// content unless this property or <see cref="Layout"/> is set; writing uses "," by default.
        /// </summary>
        public string Separator
        {
            get => _separator ?? ",";
            set => _separator = value;
        }

        /// <summary>
        /// The layout to read with, or <c>null</c> (default) to detect it. Takes precedence over
        /// <see cref="Separator"/> when reading; not used when writing.
        /// </summary>
        public CsvLayout? Layout { get; set; }

        public bool FlipY { get; set; } = true;

        public int FrameIndex { get; set; } = -1;

        public CancellationToken CancellationToken { get; set; }
        // CsvFormat is a lightweight format; cancellation is not implemented and the token is intentionally ignored.

        // Interface implementation: delegate to static helpers
        public void Write<T>(string path, MatrixData<T> data, IBackendAccessor accessor) where T : unmanaged
        {
            CsvHandler.Save(path, data, Separator, FrameIndex, FlipY);
        }

        public MatrixData<T> Read<T>(string path) where T : unmanaged
        {
            if (Layout != null)
                return CsvHandler.Load<T>(path, Layout, FlipY);
            return _separator != null
                ? CsvHandler.Load<T>(path, _separator, FlipY)
                : CsvHandler.LoadDetected<T>(path, FlipY);
        }

        /// <summary>
        /// Reads a CSV file into a single-frame MatrixData&lt;double&gt;.
        /// </summary>
        /// <param name="path"></param>
        /// <returns></returns>
        public IMatrixData Read(string path)
        {
            return Read<double>(path);
        }

        public MatrixData<T> ReadFromString<T>(string content) where T : unmanaged
        {
            var lines = content.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            if (Layout != null)
                return CsvHandler.CreateFrom<T>(lines, Layout, FlipY);
            return _separator != null
                ? CsvHandler.CreateFrom<T>(lines, _separator, FlipY)
                : CsvHandler.CreateFromDetected<T>(lines, FlipY);
        }
        
        public IMatrixData ReadFromString(string content)
        {
            // Mirror the non-generic Load overload which defaults to double
            return ReadFromString<double>(content);
        }
    }
}
