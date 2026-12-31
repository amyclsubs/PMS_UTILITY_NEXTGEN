using AmaanParkingSystem.Services;
using ClosedXML.Excel;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using System.Globalization;
using System.Text.RegularExpressions;

namespace AmaanParkingSystem.Controllers
{
    /// <summary>
    /// Internal, read-only analysis report for the web convenience fee (ADMIN only).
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

        public IActionResult Index()
        {
            if (!IsAdmin())
                return ForbiddenRedirect("Index", "Utility");

            return View();
        }

        [HttpGet]
        public async Task<IActionResult> Data(string startDate, string endDate)
        {
            if (!IsAdmin())
                return ForbiddenJson();

            if (!TryParseRange(startDate, endDate, out var start, out var end))
                return Json(new { success = false, message = "Please select a valid date range." });

            try
            {
                using var connection = await OpenConnectionAsync();

                if (!await FeeColumnExistsAsync(connection))
                    return Json(new { success = false, message = MissingColumnMessage });

                var rows = await GetRowsAsync(connection, start, end);
                var earnings = await GetEarningsAsync(connection);

                return Json(new { success = true, rows, earnings });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Convenience fee report failed");
                return Json(new { success = false, message = ex.Message });
            }
        }

        [HttpGet]
        public async Task<IActionResult> Export(string startDate, string endDate)
        {
            if (!IsAdmin())
                return ForbiddenRedirect("Index", "Utility");

            if (!TryParseRange(startDate, endDate, out var start, out var end))
                return BadRequest("Please select a valid date range.");

            try
            {
                using var connection = await OpenConnectionAsync();

                if (!await FeeColumnExistsAsync(connection))
                    return BadRequest(MissingColumnMessage);

                var rows = await GetRowsAsync(connection, start, end);
                var earnings = await GetEarningsAsync(connection);

                using var workbook = new XLWorkbook();
                BuildSummarySheet(workbook, rows, earnings, start, end);
                BuildDailySheet(workbook, rows);
                BuildTransactionSheet(workbook, rows);

                using var stream = new MemoryStream();
                workbook.SaveAs(stream);

                return File(stream.ToArray(),
                    "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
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
                ORDER BY created_on DESC";

            var rows = (await connection.QueryAsync<FeeRow>(sql,
                new { from = start, to = end.AddDays(1) }, commandTimeout: 120)).ToList();

            rows.ForEach(Classify);
            return rows;
        }

        // Fee earned today / this week (from Monday) / this month / this year, up to today.
        private static async Task<Earnings> GetEarningsAsync(SqlConnection connection)
        {
            var today = DateTime.Today;
            var week = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
            var month = new DateTime(today.Year, today.Month, 1);
            var year = new DateTime(today.Year, 1, 1);
            var from = week < year ? week : year;

            var sql = $@"
                SELECT
                    ISNULL(SUM(CASE WHEN created_on >= @today THEN f.Fee END), 0) AS TodayFee,
                    ISNULL(SUM(CASE WHEN created_on >= @today THEN 1 END), 0)     AS TodayCount,
                    ISNULL(SUM(CASE WHEN created_on >= @week  THEN f.Fee END), 0) AS WeekFee,
                    ISNULL(SUM(CASE WHEN created_on >= @week  THEN 1 END), 0)     AS WeekCount,
                    ISNULL(SUM(CASE WHEN created_on >= @month THEN f.Fee END), 0) AS MonthFee,
                    ISNULL(SUM(CASE WHEN created_on >= @month THEN 1 END), 0)     AS MonthCount,
                    ISNULL(SUM(CASE WHEN created_on >= @year  THEN f.Fee END), 0) AS YearFee,
                    ISNULL(SUM(CASE WHEN created_on >= @year  THEN 1 END), 0)     AS YearCount
                FROM {Table}
                CROSS APPLY (SELECT TRY_CONVERT(decimal(18,2), convenience_fee) AS Fee) f
                WHERE created_on >= @from AND created_on < @to AND f.Fee > 0";

            return await connection.QuerySingleAsync<Earnings>(sql,
                new { today, week, month, year, from, to = today.AddDays(1) }, commandTimeout: 120);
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

        private static void BuildSummarySheet(XLWorkbook workbook, List<FeeRow> rows, Earnings e,
            DateTime start, DateTime end)
        {
            var ws = workbook.Worksheets.Add("Summary");
            ws.Cell(1, 1).Value = "Convenience Fee Report (internal)";
            ws.Cell(1, 1).Style.Font.Bold = true;
            ws.Cell(2, 1).Value = $"{start:dd-MM-yyyy} to {end:dd-MM-yyyy}";

            WriteHeader(ws, 4, "Selected range", "KES");
            ws.Cell(5, 1).Value = "Amount (without fee)";
            ws.Cell(5, 2).Value = rows.Sum(r => r.Amount);
            ws.Cell(6, 1).Value = "Convenience fee";
            ws.Cell(6, 2).Value = rows.Sum(r => r.Fee);
            ws.Cell(7, 1).Value = "Total collected";
            ws.Cell(7, 2).Value = rows.Sum(r => r.Amount + r.Fee);

            WriteHeader(ws, 9, "Fee earned", "KES", "Transactions");
            var periods = new[]
            {
                ("Today", e.TodayFee, e.TodayCount),
                ("This week", e.WeekFee, e.WeekCount),
                ("This month", e.MonthFee, e.MonthCount),
                ("This year", e.YearFee, e.YearCount)
            };
            var line = 10;
            foreach (var (name, fee, count) in periods)
            {
                ws.Cell(line, 1).Value = name;
                ws.Cell(line, 2).Value = fee;
                ws.Cell(line, 3).Value = count;
                line++;
            }

            ws.Column(1).Width = 28;
            ws.Column(2).Width = 18;
            ws.Column(3).Width = 16;
        }

        private static void BuildDailySheet(XLWorkbook workbook, List<FeeRow> rows)
        {
            var ws = workbook.Worksheets.Add("Day Wise");
            WriteHeader(ws, 1, "Date", "Fee transactions", "Amount (KES)", "Convenience Fee (KES)", "Total (KES)");

            var line = 2;
            foreach (var day in rows.Where(r => r.CreatedOn.HasValue)
                                    .GroupBy(r => r.CreatedOn!.Value.Date)
                                    .OrderBy(g => g.Key))
            {
                ws.Cell(line, 1).Value = day.Key.ToString("dd-MM-yyyy");
                ws.Cell(line, 2).Value = day.Count(r => r.Fee > 0);
                ws.Cell(line, 3).Value = day.Sum(r => r.Amount);
                ws.Cell(line, 4).Value = day.Sum(r => r.Fee);
                ws.Cell(line, 5).Value = day.Sum(r => r.Amount + r.Fee);
                line++;
            }

            ws.Columns(1, 5).Width = 22;
        }

        private static void BuildTransactionSheet(XLWorkbook workbook, List<FeeRow> rows)
        {
            var ws = workbook.Worksheets.Add("Transactions");
            WriteHeader(ws, 1, "Date & Time", "Transaction ID", "Type", "Car Plate", "Card Number",
                "Card Name", "Entry Time", "Validation Time", "Pay Mode", "Payment Source", "Status",
                "Amount (KES)", "Convenience Fee (KES)", "Total (KES)");

            var line = 2;
            foreach (var r in rows)
            {
                ws.Cell(line, 1).Value = Format(r.CreatedOn);
                ws.Cell(line, 2).Value = r.TransactionId ?? "";
                ws.Cell(line, 3).Value = r.TransactionType ?? "";
                ws.Cell(line, 4).Value = r.CarPlate ?? "";
                ws.Cell(line, 5).Value = r.CardNo ?? "";
                ws.Cell(line, 6).Value = r.CardName ?? "";
                ws.Cell(line, 7).Value = Format(r.EntryTime);
                ws.Cell(line, 8).Value = Format(r.ValidationTime);
                ws.Cell(line, 9).Value = r.PayMode ?? "";
                ws.Cell(line, 10).Value = r.PaymentSource ?? "";
                ws.Cell(line, 11).Value = r.Status ?? "";
                ws.Cell(line, 12).Value = r.Amount;
                ws.Cell(line, 13).Value = r.Fee;
                ws.Cell(line, 14).Value = r.Amount + r.Fee;
                line++;
            }

            ws.Columns(1, 14).Width = 20;
            ws.SheetView.FreezeRows(1);
        }

        private static void WriteHeader(IXLWorksheet ws, int row, params string[] titles)
        {
            for (var i = 0; i < titles.Length; i++)
            {
                var cell = ws.Cell(row, i + 1);
                cell.Value = titles[i];
                cell.Style.Font.Bold = true;
                cell.Style.Fill.BackgroundColor = XLColor.LightGray;
            }
        }

        private static string Format(DateTime? value) =>
            value?.ToString("dd-MM-yyyy HH:mm:ss", CultureInfo.InvariantCulture) ?? "";

        // ───────────────────────── Models (private to this report) ─────────────────────────

        public class FeeRow
        {
            public string? TransactionId { get; set; }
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

        public class Earnings
        {
            public decimal TodayFee { get; set; }
            public int TodayCount { get; set; }
            public decimal WeekFee { get; set; }
            public int WeekCount { get; set; }
            public decimal MonthFee { get; set; }
            public int MonthCount { get; set; }
            public decimal YearFee { get; set; }
            public int YearCount { get; set; }
        }
    }
}