using ClosedXML.Excel;
using Dapper;
using Microsoft.Data.SqlClient;

namespace AmaanParkingSystem.Services
{
    /// <summary>
    /// Adds an "M-Pesa Receipt" column to every table in a workbook that lists a Transaction ID.
    /// The column goes at the right-hand end of the table, so other columns do not move.
    /// </summary>
    public static class MpesaReceipts
    {
        public const string Header = "M-Pesa Receipt";

        public static void AddTo(XLWorkbook workbook, SqlConnection connection)
        {
            try
            {
                var receipts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var rows = connection.Query<(string Id, string Receipt)>(@"
                    SELECT transaction_id, mpesa_receipt_number
                    FROM dbo.db_tbl_19_transactions
                    WHERE mpesa_receipt_number > '' AND transaction_id > ''", commandTimeout: 120);

                foreach (var row in rows) receipts[row.Id] = row.Receipt;

                AddColumns(workbook, receipts);
            }
            catch (Exception ex)
            {
                // the report must still download if the receipts cannot be read
                Console.WriteLine($"[Export] M-Pesa receipts not added: {ex.Message}");
            }
        }

        public static void AddColumns(XLWorkbook workbook, IReadOnlyDictionary<string, string> receipts)
        {
            foreach (var sheet in workbook.Worksheets)
            {
                var headers = sheet.CellsUsed()
                    .Where(c => c.GetString() == "Transaction ID" || c.GetString() == "transaction_id")
                    .ToList();

                foreach (var header in headers)
                {
                    var headerRow = header.Address.RowNumber;
                    var idColumn = header.Address.ColumnNumber;

                    var last = idColumn;
                    while (!sheet.Cell(headerRow, last + 1).IsEmpty()) last++;

                    // already there (e.g. an export of every database column)
                    if (Enumerable.Range(1, last).Any(c =>
                            sheet.Cell(headerRow, c).GetString() is Header or "mpesa_receipt_number"))
                        continue;

                    var target = last + 1;
                    var headerCell = sheet.Cell(headerRow, target);
                    headerCell.Style = sheet.Cell(headerRow, last).Style;
                    headerCell.Value = Header;

                    var bottom = sheet.LastRowUsed()?.RowNumber() ?? headerRow;
                    for (var row = headerRow + 1; row <= bottom; row++)
                    {
                        // the table ends at the first completely blank row
                        if (Enumerable.Range(1, last).All(c => sheet.Cell(row, c).IsEmpty())) break;

                        var cell = sheet.Cell(row, target);
                        cell.Style = sheet.Cell(row, last).Style;
                        cell.Value = receipts.TryGetValue(sheet.Cell(row, idColumn).GetString(), out var receipt)
                            ? receipt : "";
                    }

                    sheet.Column(target).Width = 18;
                }
            }
        }
    }
}
