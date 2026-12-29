using System.Text;
using System.Threading;
using Ram.Core;

namespace Ram.Import;

/// <summary>RFC 4180 reader with recovery for an unclosed quoted field.</summary>
internal static class CsvParser
{
    internal const string TooManyCellsMessage =
        "Zeile hat mehr Spalten als die Kopfzeile. Vermutlich fehlt ein Anführungszeichen.";

    private const string UnclosedQuoteMessage = "Das Anführungszeichen wurde nicht geschlossen.";

    public static CsvDocument Parse(string text, char delimiter, CancellationToken ct)
    {
        var rawRows = ParseRawRows(text, delimiter, ct);
        if (rawRows.Count == 0)
        {
            return new CsvDocument([], [], delimiter);
        }

        var header = rawRows[0];
        if (header.Error is not null)
        {
            throw new CsvParseException("Die Kopfzeile enthält ein nicht geschlossenes Anführungszeichen.");
        }

        var rows = new List<CsvRow>(rawRows.Count - 1);
        for (var i = 1; i < rawRows.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            rows.Add(NormalizeRow(rawRows[i], header.Cells.Count));
        }

        return new CsvDocument(header.Cells, rows, delimiter);
    }

    private static List<RawRow> ParseRawRows(string text, char delimiter, CancellationToken ct)
    {
        var rows = new List<RawRow>();
        var fields = new List<string>();
        var field = new StringBuilder();
        var position = 0;
        var lineNumber = 1;
        var rowStart = 0;
        var rowStartLine = 1;
        var inQuotes = false;
        var fieldStarted = false;
        var rowHasContent = false;
        var badQuote = false;

        while (true)
        {
            if ((position & 1023) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }
            if (position >= text.Length || badQuote)
            {
                if (!inQuotes && !badQuote)
                {
                    break;
                }

                fields.Add(field.ToString());
                AddRowIfPresent(rows, fields, rowStartLine, rowHasContent, UnclosedQuoteMessage);

                // Re-read from the next physical line. This prevents one bad quote
                // from consuming all following records and losing their line numbers.
                var nextLine = NextPhysicalLine(text, rowStart);
                if (nextLine >= text.Length)
                {
                    return rows;
                }

                position = nextLine;
                lineNumber = rowStartLine + 1;
                rowStart = position;
                rowStartLine = lineNumber;
                fields.Clear();
                field.Clear();
                inQuotes = false;
                badQuote = false;
                fieldStarted = false;
                rowHasContent = false;
                continue;
            }

            if (inQuotes)
            {
                var quotedCharacter = text[position];
                if (quotedCharacter == '"')
                {
                    if (position + 1 < text.Length && text[position + 1] == '"')
                    {
                        field.Append('"');
                        position += 2;
                    }
                    else
                    {
                        inQuotes = false;
                        position++;
                        // Text right after a closing quote means that this quote belongs to a later
                        // row: without this check, several rows would silently become one account.
                        badQuote = position < text.Length && text[position] != delimiter
                            && text[position] is not ('\r' or '\n');
                    }
                    continue;
                }

                if (quotedCharacter is '\r' or '\n')
                {
                    AppendLineBreak(text, ref position, field);
                    lineNumber++;
                    continue;
                }

                field.Append(quotedCharacter);
                rowHasContent = true;
                position++;
                continue;
            }

            var character = text[position];
            if (character == delimiter)
            {
                fields.Add(field.ToString());
                field.Clear();
                fieldStarted = false;
                position++;
                continue;
            }

            if (character is '\r' or '\n')
            {
                fields.Add(field.ToString());
                AddRowIfPresent(rows, fields, rowStartLine, rowHasContent, null);
                fields.Clear();
                field.Clear();
                fieldStarted = false;
                rowHasContent = false;
                ConsumeLineBreak(text, ref position);
                lineNumber++;
                rowStart = position;
                rowStartLine = lineNumber;
                continue;
            }

            if (character == '"' && !fieldStarted)
            {
                inQuotes = true;
                fieldStarted = true;
                rowHasContent = true;
                position++;
                continue;
            }

            field.Append(character);
            fieldStarted = true;
            rowHasContent = true;
            position++;
        }

        if (rowHasContent || fields.Count > 0 || field.Length > 0)
        {
            fields.Add(field.ToString());
            AddRowIfPresent(rows, fields, rowStartLine, rowHasContent, null);
        }

        return rows;
    }

    private static CsvRow NormalizeRow(RawRow row, int headerCount)
    {
        IReadOnlyList<string> cells = row.Cells;
        if (row.Cells.Count < headerCount)
        {
            var padded = new string[headerCount];
            for (var i = 0; i < headerCount; i++)
            {
                padded[i] = i < row.Cells.Count ? row.Cells[i] : "";
            }
            cells = padded;
        }

        var error = row.Error;
        if (error is null && row.Cells.Count > headerCount)
        {
            for (var i = headerCount; i < row.Cells.Count; i++)
            {
                if (row.Cells[i].Length != 0)
                {
                    error = TooManyCellsMessage;
                    break;
                }
            }
        }

        return new CsvRow(row.LineNumber, cells, error);
    }

    private static void AddRowIfPresent(
        List<RawRow> rows,
        List<string> fields,
        int lineNumber,
        bool rowHasContent,
        string? error)
    {
        if (!rowHasContent || (error is null && fields.TrueForAll(string.IsNullOrWhiteSpace)))
        {
            return;
        }
        rows.Add(new RawRow(lineNumber, fields.ToArray(), error));
    }

    private static void AppendLineBreak(string text, ref int position, StringBuilder field)
    {
        if (text[position] == '\r' && position + 1 < text.Length && text[position + 1] == '\n')
        {
            field.Append("\r\n");
            position += 2;
        }
        else
        {
            field.Append(text[position]);
            position++;
        }
    }

    private static void ConsumeLineBreak(string text, ref int position)
    {
        if (text[position] == '\r' && position + 1 < text.Length && text[position + 1] == '\n')
        {
            position += 2;
        }
        else
        {
            position++;
        }
    }

    private static int NextPhysicalLine(string text, int start)
    {
        for (var i = start; i < text.Length; i++)
        {
            if (text[i] is not ('\r' or '\n'))
            {
                continue;
            }
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                return i + 2;
            }
            return i + 1;
        }
        return text.Length;
    }

    private sealed record RawRow(int LineNumber, IReadOnlyList<string> Cells, string? Error);
}

internal sealed class CsvParseException(string message) : Exception(message);
