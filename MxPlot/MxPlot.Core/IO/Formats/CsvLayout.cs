using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace MxPlot.Core.IO.Formats
{
    /// <summary>
    /// Describes where the table of numbers is in a delimited text file: the separator, the number of
    /// lines before the first data row, and the number of columns.
    /// </summary>
    /// <param name="Separator">
    /// The string between two values. A single space stands for any run of spaces and tabs.
    /// </param>
    /// <param name="HeaderLines">The number of lines, blank ones included, before the first data row.</param>
    /// <param name="ColumnCount">The number of values in a data row.</param>
    public sealed record CsvLayout(string Separator, int HeaderLines, int ColumnCount)
    {
        /// <summary>The separators <see cref="Detect(IReadOnlyList{string})"/> tries, in order of preference.</summary>
        public static IReadOnlyList<string> CandidateSeparators { get; } = [",", "\t", ";", " "];

        // The sample is large enough for detection once it has both this many characters and lines.
        // A row of a large image alone can exceed the character count.
        private const int SampleChars = 64 * 1024;
        private const int SampleLines = 20;
        // Upper limit for a file whose lines are extremely long.
        private const int MaxSampleChars = 4 * 1024 * 1024;

        // Rows of equal width that mark the beginning of the table.
        private const int MinRows = 3;

        /// <summary>
        /// Reads the first lines of a file for <see cref="Detect(IReadOnlyList{string})"/> or a preview.
        /// Returns <c>null</c> if the content is binary, i.e. contains control characters that do not
        /// occur in text. Characters outside ASCII are allowed. An incomplete last line is left out.
        /// </summary>
        public static IReadOnlyList<string>? ReadSample(string path)
        {
            using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var text = new StringBuilder();
            var buffer = new char[16 * 1024];
            int newLines = 0;
            bool complete = false;
            while (text.Length < MaxSampleChars && (text.Length < SampleChars || newLines < SampleLines))
            {
                int read = reader.ReadBlock(buffer, 0, buffer.Length);
                if (read == 0)
                {
                    complete = true;
                    break;
                }
                for (int i = 0; i < read; i++)
                {
                    char c = buffer[i];
                    if (c == '\n')
                        newLines++;
                    // 0x1A is the end-of-file mark some old programs append to text files.
                    else if (char.IsControl(c) && c is not ('\r' or '\t' or '\f' or '\v' or '\x1A' or '\x85'))
                        return null;
                }
                text.Append(buffer, 0, read);
            }

            var lines = new List<string>();
            using var lineReader = new StringReader(text.ToString());
            while (lineReader.ReadLine() is { } line)
                lines.Add(line);
            if (!complete && lines.Count > 0)
                lines.RemoveAt(lines.Count - 1);
            return lines;
        }

        /// <summary>
        /// Finds the table of numbers in the given lines, trying every candidate separator.
        /// Returns <c>null</c> if the lines do not contain a table that makes up most of the text.
        /// Only the first lines are examined, so passing a whole file is inexpensive.
        /// </summary>
        public static CsvLayout? Detect(IReadOnlyList<string> lines)
        {
            CsvLayout? best = null;
            int bestRows = 0;
            CsvLayout? singleColumn = null;
            foreach (var separator in CandidateSeparators)
            {
                var layout = Detect(lines, separator, out int rows);
                if (layout == null)
                    continue;
                if (layout.ColumnCount == 1)
                {
                    singleColumn ??= layout;
                }
                else if (rows > bestRows)
                {
                    best = layout;
                    bestRows = rows;
                }
            }
            return best ?? singleColumn;
        }

        /// <summary>Finds the table of numbers in the given lines, using the given separator.</summary>
        public static CsvLayout? Detect(IReadOnlyList<string> lines, string separator)
            => Detect(lines, separator, out _);

        private static CsvLayout? Detect(IReadOnlyList<string> lines, string separator, out int rowCount)
        {
            // Field count of each line: 0 = blank or comment, -1 = text, otherwise a row of numbers.
            var widths = new List<int>();
            int chars = 0;
            for (int i = 0; i < lines.Count; i++)
            {
                if (chars >= SampleChars && i >= SampleLines)
                    break;
                chars += lines[i].Length;
                widths.Add(ClassifyLine(lines[i], separator));
            }

            int textBefore = 0;
            int start = 0;
            while (start < widths.Count)
            {
                int width = widths[start];
                if (width <= 0)
                {
                    if (width < 0) textBefore++;
                    start++;
                    continue;
                }

                int end = start;
                int run = 0;
                while (end < widths.Count && (widths[end] == width || widths[end] == 0))
                {
                    if (widths[end] == width) run++;
                    end++;
                }

                // A table shorter than MinRows is accepted only if it closes the file and is not
                // outweighed by the lines before it, e.g. one label line and one row.
                bool longEnough = run >= MinRows || (end == widths.Count && run >= textBefore);
                if (longEnough)
                {
                    int rows = 0, others = 0;
                    for (int i = start; i < widths.Count; i++)
                    {
                        if (widths[i] == width) rows++;
                        else if (widths[i] != 0) others++;
                    }
                    if (rows >= others)
                    {
                        rowCount = rows;
                        return new CsvLayout(separator, start, width);
                    }
                }
                textBefore += run;
                start = end;
            }
            rowCount = 0;
            return null;
        }

        /// <summary>
        /// Creates the layout for a header size chosen by the user. The column count is that of the
        /// first line after the header that is neither blank nor a comment, or 0 if there is none.
        /// </summary>
        public static CsvLayout FromHeaderLines(IReadOnlyList<string> lines, string separator, int headerLines)
        {
            for (int i = Math.Max(0, headerLines); i < lines.Count; i++)
            {
                if (!IsBlankOrComment(lines[i]))
                    return new CsvLayout(separator, headerLines, SplitLine(lines[i], separator).Length);
            }
            return new CsvLayout(separator, headerLines, 0);
        }

        /// <summary>
        /// Splits a line into fields. Surrounding double quotes are removed, a separator between quotes
        /// does not split, and a doubled quote stands for one quote character. Fields are trimmed.
        /// </summary>
        public static string[] SplitLine(string line, string separator)
        {
            bool whitespace = separator == " ";
            if (!line.Contains('"'))
            {
                return whitespace
                    ? line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                    : line.Split(separator, StringSplitOptions.TrimEntries);
            }

            var fields = new List<string>();
            var field = new StringBuilder();
            bool quoted = false; // inside quotes
            bool hasQuotes = false; // the current field had quotes, so it exists even when empty
            int i = 0;
            while (i < line.Length)
            {
                char c = line[i];
                if (quoted)
                {
                    if (c != '"')
                        field.Append(c);
                    else if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                        quoted = false;
                    i++;
                }
                else if (c == '"' && !hasQuotes && string.IsNullOrWhiteSpace(field.ToString()))
                {
                    field.Clear();
                    quoted = true;
                    hasQuotes = true;
                    i++;
                }
                else if (whitespace && char.IsWhiteSpace(c))
                {
                    if (field.Length > 0 || hasQuotes)
                        EndField();
                    i++;
                }
                else if (!whitespace && string.CompareOrdinal(line, i, separator, 0, separator.Length) == 0)
                {
                    EndField();
                    i += separator.Length;
                }
                else
                {
                    field.Append(c);
                    i++;
                }
            }
            if (!whitespace || field.Length > 0 || hasQuotes)
                EndField();
            return [.. fields];

            void EndField()
            {
                fields.Add(field.ToString().Trim());
                field.Clear();
                hasQuotes = false;
            }
        }

        /// <summary>
        /// Returns the fields of a line after the header, or <c>null</c> if the line is not a data row.
        /// A row in which only some fields are readable is still a row, because leaving it out would
        /// move every following row.
        /// </summary>
        internal string[]? SplitDataRow(string line)
        {
            if (IsBlankOrComment(line))
                return null;
            var fields = SplitLine(line, Separator);
            if (!Array.Exists(fields, IsValue))
                return null;
            return fields.Length == ColumnCount || IsValue(fields[0]) ? fields : null;
        }

        /// <summary>
        /// Parses one field. Thousands separators are rejected: "1,5" is more likely a decimal comma,
        /// and reading it as 15 would be silently wrong.
        /// </summary>
        internal static bool TryParseValue(string field, out double value)
        {
            if (field == "--")
            {
                value = double.NaN;
                return true;
            }
            return double.TryParse(field, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        private static bool IsValue(string field) => TryParseValue(field, out _);

        private static bool IsBlankOrComment(string line)
        {
            var s = line.AsSpan().TrimStart();
            return s.IsEmpty || s[0] is '#' or '%' or '\x1A' || s.StartsWith("//");
        }

        private static int ClassifyLine(string line, string separator)
        {
            if (IsBlankOrComment(line))
                return 0;
            var fields = SplitLine(line, separator);
            bool anyValue = false;
            foreach (var field in fields)
            {
                if (field.Length == 0)
                    continue;
                if (!IsValue(field))
                    return -1;
                anyValue = true;
            }
            // A line of separators only, as spreadsheets write for empty rows, counts as blank.
            return anyValue ? fields.Length : 0;
        }
    }
}
