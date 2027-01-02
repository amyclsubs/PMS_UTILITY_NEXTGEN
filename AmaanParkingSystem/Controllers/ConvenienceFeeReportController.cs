using AmaanParkingSystem.Services;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using System.Globalization;
using System.Text.RegularExpressions;

namespace AmaanParkingSystem.Controllers
{
    /// <summary>
    /// Read-only report of payments that carry a convenience fee (all logged-in roles).
    /// Self-contained: does not change or depend on the existing report services.
    /// </summary>
    public class ConvenienceFeeReportController : BaseController
    {
        private readonly IConnectionStringService _connStrService;
        private readonly ILogger<ConvenienceFeeReportController> _logger;

        private const string Table = "[AMAAN_PMS].[dbo].[db_tbl_19_transactions]";

        public ConvenienceFeeReportController(IConnectionStringService connStrService,
            ILogger<ConvenienceFeeReportController> logger)
        {
            _connStrService = connStrService;
            _logger = logger;
        }

        public IActionResult Index() => View();

        [HttpGet]
        public async Task<IActionResult> Data(string startDate, string endDate)
        {
            if (!TryParseRange(startDate, endDate, out var start, out var end))
                return Json(new { success = false, message = "Please select a valid date range." });

            try
            {
                using var connection = await OpenConnectionAsync();

                if (!await FeeColumnExistsAsync(connection))
                    return Json(new { success = false, message = MissingColumnMessage });

                var rows = await GetRowsAsync(connection, start, end);

                return Json(new { success = true, rows });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Convenience fee report failed");
                return Json(new { success = false, message = ex.Message });
            }
        }

        [HttpGet]
        public async Task<IActionResult> Export(string startDate, string endDate, string? search)
        {
            if (!TryParseRange(startDate, endDate, out var start, out var end))
                return BadRequest("Please select a valid date range.");

            try
            {
                using var connection = await OpenConnectionAsync();

                if (!await FeeColumnExistsAsync(connection))
                    return BadRequest(MissingColumnMessage);

                var rows = await GetRowsAsync(connection, start, end);
                var term = (search ?? "").Trim();
                if (term.Length > 0)
                    rows = rows.Where(r => new[] { r.TransactionId, r.MpesaReceipt, r.CarPlate, r.CardNo, r.CardName, r.PayMode, r.PaymentSource }
                        .Any(v => v != null && v.Contains(term, StringComparison.OrdinalIgnoreCase))).ToList();

                return File(BuildExcel(rows), ReportExport.ContentType,
                    $"ConvenienceFee_{start:yyyyMMdd}_{end:yyyyMMdd}.xlsx");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Convenience fee export failed");
                return BadRequest("Export failed: " + ex.Message);
            }
        }

        // ───────────────────────── Data access (SELECT only) ─────────────────────────

        private const string MissingColumnMessage =
            "Column 'convenience_fee' was not found in db_tbl_19_transactions on this database.";

        private async Task<SqlConnection> OpenConnectionAsync()
        {
            var connectionString = _connStrService.GetConnectionString();
            if (string.IsNullOrEmpty(connectionString))
                throw new InvalidOperationException("Database connection is not configured.");

            var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            return connection;
        }

        private static async Task<bool> FeeColumnExistsAsync(SqlConnection connection)
        {
            var count = await connection.ExecuteScalarAsync<int>(@"
                SELECT COUNT(*) FROM [AMAAN_PMS].sys.columns
                WHERE object_id = OBJECT_ID(N'AMAAN_PMS.dbo.db_tbl_19_transactions')
                  AND name = N'convenience_fee'");
            return count > 0;
        }

        private static async Task<List<FeeRow>> GetRowsAsync(SqlConnection connection, DateTime start, DateTime end)
        {
            var sql = $@"
                SELECT
                    transaction_id      AS TransactionId,
                    mpesa_receipt_number AS MpesaReceipt,
                    car_plate_no        AS CarPlate,
                    cardno              AS CardNo,
                    cardname            AS CardName,
                    transaction_type    AS TransactionType,
                    payment_source      AS PaymentSource,
                    validation_paymode  AS ValidationPayMode,
                    revalidation_paymode AS RevalidationPayMode,
                    transaction_status  AS Status,
                    entry_time          AS EntryTime,
                    validation_time     AS ValidationTime,
                    created_on          AS CreatedOn,
                    ISNULL(TRY_CONVERT(decimal(18,2), paidamount), 0)      AS Amount,
                    ISNULL(TRY_CONVERT(decimal(18,2), convenience_fee), 0) AS Fee
                FROM {Table}
                WHERE created_on >= @from AND created_on < @to
                  AND TRY_CONVERT(decimal(18,2), convenience_fee) > 0
                ORDER BY created_on DESC";

            var rows = (await connection.QueryAsync<FeeRow>(sql,
                new { from = start, to = end.AddDays(1) }, commandTimeout: 120)).ToList();

            rows.ForEach(Classify);
            return rows;
        }

        // Same source / pay mode rules as the Daily Collection transactions report.
        private static void Classify(FeeRow row)
        {
            var paymentSource = (row.PaymentSource ?? "").Trim();
            var isTopUp = (row.TransactionType ?? "").Replace("-", "").Trim()
                .Equals("TOPUP", StringComparison.OrdinalIgnoreCase);
            var match = Regex.Match(paymentSource, @"^(.+?)\((.+?)\)$");

            if (isTopUp && match.Success)
            {
                row.Source = match.Groups[1].Value.Trim();
                row.PayMode = match.Groups[2].Value.Trim();
                return;
            }

            row.Source = paymentSource.Length == 0 ? "Server" : paymentSource;
            row.PayMode = !string.IsNullOrWhiteSpace(row.ValidationPayMode) ? row.ValidationPayMode.Trim()
                        : !string.IsNullOrWhiteSpace(row.RevalidationPayMode) ? row.RevalidationPayMode.Trim()
                        : "N/A";
        }

        private static bool TryParseRange(string startDate, string endDate, out DateTime start, out DateTime end)
        {
            end = default;
            return DateTime.TryParseExact(startDate, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                       DateTimeStyles.None, out start)
                && DateTime.TryParseExact(endDate, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                       DateTimeStyles.None, out end)
                && start <= end && start.Year >= 2000 && end.Year <= 2100;
        }

        // ───────────────────────── Excel ─────────────────────────

        private static byte[] BuildExcel(List<FeeRow> rows)
        {
            var lines = rows.Select(r => new object?[]
            {
                r.CreatedOn, r.TransactionId, r.MpesaReceipt, r.TransactionType, r.CarPlate, r.CardNo, r.CardName,
                r.EntryTime, r.ValidationTime, r.PayMode, r.PaymentSource, r.Status,
                r.Amount, r.Fee, r.Amount + r.Fee
            }).ToList();

            lines.Add(new object?[] { "TOTAL", "", "", "", "", "", "", "", "", "", "", "",
                rows.Sum(r => r.Amount), rows.Sum(r => r.Fee), rows.Sum(r => r.Amount + r.Fee) });

            return ReportExport.Build("Convenience Fee", new[]
            {
                "Date & Time", "Transaction ID", "M-Pesa Receipt", "Type", "Car Plate", "Card Number", "Card Name",
                "Entry Time", "Validation Time", "Pay Mode", "Payment Source", "Status",
                "Amount (KES)", "Convenience Fee (KES)", "Total (KES)"
            }, lines);
        }

        // ───────────────────────── Models (private to this report) ─────────────────────────

        public class FeeRow
        {
            public string? TransactionId { get; set; }
            public string? MpesaReceipt { get; set; }
            public string? CarPlate { get; set; }
            public string? CardNo { get; set; }
            public string? CardName { get; set; }
            public string? TransactionType { get; set; }
            public string? PaymentSource { get; set; }
            public string? ValidationPayMode { get; set; }
            public string? RevalidationPayMode { get; set; }
            public string? Status { get; set; }
            public DateTime? EntryTime { get; set; }
            public DateTime? ValidationTime { get; set; }
            public DateTime? CreatedOn { get; set; }
            public decimal Amount { get; set; }
            public decimal Fee { get; set; }
            public string? Source { get; set; }
            public string? PayMode { get; set; }
        }
    }
}
