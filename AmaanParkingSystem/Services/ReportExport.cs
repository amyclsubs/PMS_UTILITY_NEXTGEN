using ClosedXML.Excel;
using System.Globalization;

namespace AmaanParkingSystem.Services
{
    /// <summary>Date range, search text and Excel helpers shared by the record pages.</summary>
    public static class ReportExport
    {
        public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

        public static bool TryRange(string? startDate, string? endDate, out DateTime start, out DateTime end)
        {
            end = default;
            return DateTime.TryParseExact(startDate, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                       DateTimeStyles.None, out start)
                && DateTime.TryParseExact(endDate, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                       DateTimeStyles.None, out end)
                && start <= end && start.Year >= 2000 && end.Year <= 2100;
        }

        /// <summary>"contains" pattern for LIKE; null when the box is empty.</summary>
        public static string? Like(string? search)
        {
            var s = (search ?? "").Trim();
            return s.Length == 0 ? null
                : "%" + s.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%";
        }

        public static byte[] Build(string sheet, string[] headers, IEnumerable<object?[]> rows)
        {
            using var workbook = new XLWorkbook();
            var ws = workbook.Worksheets.Add(sheet);

            for (var c = 0; c < headers.Length; c++)
            {
                var cell = ws.Cell(1, c + 1);
                cell.Value = headers[c];
                cell.Style.Font.Bold = true;
                cell.Style.Fill.BackgroundColor = XLColor.LightGray;
            }

            var line = 2;
            foreach (var row in rows)
            {
                for (var c = 0; c < row.Length; c++)
                {
                    var cell = ws.Cell(line, c + 1);
                    if (row[c] is decimal number) cell.Value = number;
                    else if (row[c] is DateTime date) cell.Value = date.ToString("dd-MM-yyyy HH:mm:ss", CultureInfo.InvariantCulture);
                    else cell.Value = row[c]?.ToString() ?? "";
                }
                line++;
            }

            ws.Columns(1, headers.Length).Width = 22;
            ws.SheetView.FreezeRows(1);

            using var stream = new MemoryStream();
            workbook.SaveAs(stream);
            return stream.ToArray();
        }
    }
}
