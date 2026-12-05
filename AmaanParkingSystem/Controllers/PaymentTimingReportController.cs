using AmaanParkingSystem.Controllers;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using ClosedXML.Excel;
public class PaymentTimingReportController : BaseController
{
    private readonly ILogger<PaymentTimingReportController> _logger;

    // A car that pays within this many seconds of exiting is counted as "paid at exit".
    private const int GraceSeconds = 120;

    // Maximum detail rows sent to the browser (the summary counts are always complete).
    private const int MaxDetailRows = 5000;

    public PaymentTimingReportController(ILogger<PaymentTimingReportController> logger)
    {
        _logger = logger;
    }

    // ─── Page ──────────────────────────────────────────────────────────────────
    [HttpGet]
    public IActionResult Index()
    {
        try
        {
            return View();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error loading payment timing report page");
            return StatusCode(500, "Error loading report page");
        }
    }

    // ─── Summary + detail rows ─────────────────────────────────────────────────
    [HttpPost]
    public IActionResult GetPaymentTimingData(DateTime? startDate, DateTime? endDate, string filterType = "today", string category = "ALL")
    {
        try
        {
            if (!TryResolveRange(filterType, startDate, endDate, out var start, out var end))
            {
                return Json(new { success = false, message = "Please select valid date range" });
            }

            category = (category ?? "ALL").Trim().ToUpperInvariant();
            if (category != "ALL" && category != "BEFORE" && category != "ATEXIT" && category != "NOPAY" && category != "CHECK")
            {
                category = "ALL";
            }

            using var conn = new SqlConnection(GetDynamicConnectionString());

            var args = new
            {
                StartDate = start,
                EndDate = end,
                GraceSec = GraceSeconds,
                Category = category,
                MaxRows = MaxDetailRows
            };

            var summary = conn.QuerySingle<PaymentTimingSummaryModel>(ClassifiedCte + @"
                SELECT
                    ISNULL(SUM(CASE WHEN category = 'BEFORE' THEN 1 ELSE 0 END), 0) AS paid_before_exit,
                    ISNULL(SUM(CASE WHEN category = 'ATEXIT' THEN 1 ELSE 0 END), 0) AS paid_at_exit,
                    ISNULL(SUM(CASE WHEN category = 'NOPAY'  THEN 1 ELSE 0 END), 0) AS no_payment,
                    ISNULL(SUM(CASE WHEN category = 'CHECK'  THEN 1 ELSE 0 END), 0) AS data_check,
                    COUNT(*) AS total
                FROM y", args, commandTimeout: 120);

            var rows = conn.Query<PaymentTimingRowModel>(ClassifiedCte + @"
                SELECT TOP (@MaxRows)
                    id, car_plate_no, cardno, entry_time, pay_time, exit_time,
                    gap_sec, category, paid_amount, pay_mode, exit_lane_name, visits
                FROM y
                WHERE (@Category = 'ALL' OR category = @Category)
                ORDER BY exit_time DESC, id DESC", args, commandTimeout: 120).ToList();

            int categoryTotal = category switch
            {
                "BEFORE" => summary.paid_before_exit,
                "ATEXIT" => summary.paid_at_exit,
                "NOPAY" => summary.no_payment,
                "CHECK" => summary.data_check,
                _ => summary.total
            };

            return Json(new
            {
                success = true,
                graceSeconds = GraceSeconds,
                summary = summary,
                data = rows,
                rowsCapped = categoryTotal > rows.Count,
                maxRows = MaxDetailRows,
                dateRange = $"{start:dd-MMM-yyyy} to {end:dd-MMM-yyyy}"
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error loading payment timing report data");
            return Json(new { success = false, message = ex.Message });
        }
    }

    // ─── Repeated cars (same plate more than once in the period) ───────────────
    [HttpPost]
    public IActionResult GetRepeatedCars(DateTime? startDate, DateTime? endDate, string filterType = "today")
    {
        try
        {
            if (!TryResolveRange(filterType, startDate, endDate, out var start, out var end))
            {
                return Json(new { success = false, message = "Please select valid date range" });
            }

            using var conn = new SqlConnection(GetDynamicConnectionString());

            var data = conn.Query<RepeatedCarModel>(ClassifiedCte + @"
                SELECT TOP (1000)
                    LTRIM(RTRIM(car_plate_no)) AS car_plate_no,
                    COUNT(*) AS visits,
                    SUM(CASE WHEN category = 'BEFORE' THEN 1 ELSE 0 END) AS paid_before_exit,
                    SUM(CASE WHEN category = 'ATEXIT' THEN 1 ELSE 0 END) AS paid_at_exit,
                    SUM(CASE WHEN category = 'NOPAY'  THEN 1 ELSE 0 END) AS no_payment,
                    MIN(exit_time) AS first_exit,
                    MAX(exit_time) AS last_exit
                FROM y
                WHERE visits > 1
                GROUP BY LTRIM(RTRIM(car_plate_no))
                ORDER BY COUNT(*) DESC, LTRIM(RTRIM(car_plate_no))",
                new { StartDate = start, EndDate = end, GraceSec = GraceSeconds },
                commandTimeout: 120).ToList();

            return Json(new { success = true, data = data, recordCount = data.Count });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error loading repeated cars");
            return Json(new { success = false, message = ex.Message });
        }
    }

    // ─── Helpers ───────────────────────────────────────────────────────────────
    // ─── Excel export (all sheets in one file) ─────────────────────────────────
    [HttpPost]
    public IActionResult ExportExcel(DateTime? startDate, DateTime? endDate, string filterType = "today")
    {
        try
        {
            if (!TryResolveRange(filterType, startDate, endDate, out var start, out var end))
            {
                return BadRequest("Please select valid date range");
            }

            using var conn = new SqlConnection(GetDynamicConnectionString());
            var args = new { StartDate = start, EndDate = end, GraceSec = GraceSeconds };

            var rows = conn.Query<PaymentTimingRowModel>(ClassifiedCte + @"
                SELECT id, car_plate_no, cardno, entry_time, pay_time, exit_time,
                       gap_sec, category, paid_amount, pay_mode, exit_lane_name, visits
                FROM y
                ORDER BY exit_time DESC, id DESC", args, commandTimeout: 300).ToList();

            var repeated = conn.Query<RepeatedCarModel>(ClassifiedCte + @"
                SELECT
                    LTRIM(RTRIM(car_plate_no)) AS car_plate_no,
                    COUNT(*) AS visits,
                    SUM(CASE WHEN category = 'BEFORE' THEN 1 ELSE 0 END) AS paid_before_exit,
                    SUM(CASE WHEN category = 'ATEXIT' THEN 1 ELSE 0 END) AS paid_at_exit,
                    SUM(CASE WHEN category = 'NOPAY'  THEN 1 ELSE 0 END) AS no_payment,
                    MIN(exit_time) AS first_exit,
                    MAX(exit_time) AS last_exit
                FROM y
                WHERE visits > 1
                GROUP BY LTRIM(RTRIM(car_plate_no))
                ORDER BY COUNT(*) DESC, LTRIM(RTRIM(car_plate_no))", args, commandTimeout: 300).ToList();

            using var wb = new XLWorkbook();

            // Sheet 1: Summary
            var ws = wb.Worksheets.Add("Summary");
            ws.Cell(1, 1).Value = "Payment Timing Report";
            ws.Cell(1, 1).Style.Font.Bold = true;
            ws.Cell(1, 1).Style.Font.FontSize = 14;
            ws.Cell(2, 1).Value = "Period";
            ws.Cell(2, 2).Value = $"{start:dd-MMM-yyyy} to {end:dd-MMM-yyyy}";
            ws.Cell(3, 1).Value = "Paid-at-exit grace";
            ws.Cell(3, 2).Value = $"{GraceSeconds} seconds";

            ws.Cell(5, 1).Value = "Category";
            ws.Cell(5, 2).Value = "Count";
            ws.Cell(5, 3).Value = "Percent";
            ws.Range(5, 1, 5, 3).Style.Font.Bold = true;
            ws.Range(5, 1, 5, 3).Style.Fill.BackgroundColor = XLColor.FromHtml("#212529");
            ws.Range(5, 1, 5, 3).Style.Font.FontColor = XLColor.White;

            int total = rows.Count;
            var summaryLines = new (string Label, int Count)[]
            {
                ("Total Exits", total),
                ("Paid Before Exit", rows.Count(r => r.category == "BEFORE")),
                ("Paid at Exit", rows.Count(r => r.category == "ATEXIT")),
                ("No Payment", rows.Count(r => r.category == "NOPAY")),
                ("Data Check", rows.Count(r => r.category == "CHECK")),
                ("Repeated Cars (plates)", repeated.Count)
            };
            int sr = 6;
            foreach (var line in summaryLines)
            {
                ws.Cell(sr, 1).Value = line.Label;
                ws.Cell(sr, 2).Value = line.Count;
                if (line.Label != "Repeated Cars (plates)")
                {
                    ws.Cell(sr, 3).Value = total > 0 ? Math.Round(line.Count * 100.0 / total, 1) : 0;
                    ws.Cell(sr, 3).Style.NumberFormat.Format = "0.0\"%\"";
                }
                sr++;
            }
            ws.Column(1).Width = 26;
            ws.Column(2).Width = 28;
            ws.Column(3).Width = 12;

            // Sheets 2-7: detail sheets
            AddDetailSheet(wb, "All Exits", rows);
            AddDetailSheet(wb, "Paid Before Exit", rows.Where(r => r.category == "BEFORE").ToList());
            AddDetailSheet(wb, "Paid at Exit", rows.Where(r => r.category == "ATEXIT").ToList());
            AddDetailSheet(wb, "No Payment", rows.Where(r => r.category == "NOPAY").ToList());
            AddDetailSheet(wb, "Data Check", rows.Where(r => r.category == "CHECK").ToList());

            // Sheet 8: Repeated cars
            var wr = wb.Worksheets.Add("Repeated Cars");
            string[] rh = { "Plate No", "Visits", "Paid Before Exit", "Paid at Exit", "No Payment", "First Exit", "Last Exit" };
            for (int c = 0; c < rh.Length; c++) wr.Cell(1, c + 1).Value = rh[c];
            StyleHeader(wr.Range(1, 1, 1, rh.Length));
            int rr = 2;
            foreach (var r in repeated)
            {
                wr.Cell(rr, 1).Value = r.car_plate_no ?? "";
                wr.Cell(rr, 2).Value = r.visits;
                wr.Cell(rr, 3).Value = r.paid_before_exit;
                wr.Cell(rr, 4).Value = r.paid_at_exit;
                wr.Cell(rr, 5).Value = r.no_payment;
                if (r.first_exit.HasValue) { wr.Cell(rr, 6).Value = r.first_exit.Value; wr.Cell(rr, 6).Style.NumberFormat.Format = "dd-mmm-yyyy hh:mm:ss"; }
                if (r.last_exit.HasValue) { wr.Cell(rr, 7).Value = r.last_exit.Value; wr.Cell(rr, 7).Style.NumberFormat.Format = "dd-mmm-yyyy hh:mm:ss"; }
                rr++;
            }
            wr.SheetView.FreezeRows(1);
            wr.Columns().AdjustToContents();

            using var ms = new MemoryStream();
            wb.SaveAs(ms);
            var fileName = $"PaymentTimingReport_{start:yyyyMMdd}_{end:yyyyMMdd}.xlsx";
            return File(ms.ToArray(),
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                fileName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error exporting payment timing report");
            return StatusCode(500, ex.Message);
        }
    }

    private static void StyleHeader(IXLRange range)
    {
        range.Style.Font.Bold = true;
        range.Style.Font.FontColor = XLColor.White;
        range.Style.Fill.BackgroundColor = XLColor.FromHtml("#212529");
    }

    private static string StatusText(string? cat) => cat switch
    {
        "BEFORE" => "Paid Before Exit",
        "ATEXIT" => "Paid at Exit",
        "NOPAY" => "No Payment",
        "CHECK" => "Check Data",
        _ => cat ?? ""
    };

    private static string GapText(int? sec)
    {
        if (!sec.HasValue) return "-";
        var sign = sec.Value < 0 ? "-" : "";
        int s = Math.Abs(sec.Value);
        int h = s / 3600, m = (s % 3600) / 60, r = s % 60;
        if (h > 0) return $"{sign}{h}h {m}m {r}s";
        if (m > 0) return $"{sign}{m}m {r}s";
        return $"{sign}{r}s";
    }

    private static void AddDetailSheet(XLWorkbook wb, string sheetName, List<PaymentTimingRowModel> data)
    {
        var ws = wb.Worksheets.Add(sheetName);
        string[] headers = { "Id", "Plate No", "Card No", "Entry Time", "Paid Time", "Exit Time",
                             "Paid to Exit", "Status", "Paid Amount", "Pay Mode", "Exit Lane", "Repeat" };
        for (int c = 0; c < headers.Length; c++) ws.Cell(1, c + 1).Value = headers[c];
        StyleHeader(ws.Range(1, 1, 1, headers.Length));

        const string dtFmt = "dd-mmm-yyyy hh:mm:ss";
        int row = 2;
        foreach (var r in data)
        {
            ws.Cell(row, 1).Value = r.id;
            ws.Cell(row, 2).Value = r.car_plate_no ?? "";
            ws.Cell(row, 3).Value = r.cardno ?? "";
            if (r.entry_time.HasValue) { ws.Cell(row, 4).Value = r.entry_time.Value; ws.Cell(row, 4).Style.NumberFormat.Format = dtFmt; }
            if (r.pay_time.HasValue) { ws.Cell(row, 5).Value = r.pay_time.Value; ws.Cell(row, 5).Style.NumberFormat.Format = dtFmt; }
            if (r.exit_time.HasValue) { ws.Cell(row, 6).Value = r.exit_time.Value; ws.Cell(row, 6).Style.NumberFormat.Format = dtFmt; }
            ws.Cell(row, 7).Value = GapText(r.gap_sec);
            ws.Cell(row, 8).Value = StatusText(r.category);
            if (r.paid_amount.HasValue) { ws.Cell(row, 9).Value = r.paid_amount.Value; ws.Cell(row, 9).Style.NumberFormat.Format = "#,##0.00"; }
            ws.Cell(row, 10).Value = r.pay_mode ?? "";
            ws.Cell(row, 11).Value = r.exit_lane_name ?? "";
            ws.Cell(row, 12).Value = r.visits > 1 ? "Repeat x" + r.visits : "";
            row++;
        }

        ws.SheetView.FreezeRows(1);
        if (data.Count > 0) ws.Range(1, 1, row - 1, headers.Length).SetAutoFilter();
        ws.Columns().AdjustToContents();
    }

    private static bool TryResolveRange(string? filterType, DateTime? startDate, DateTime? endDate, out DateTime start, out DateTime end)
    {
        var today = DateTime.Today;

        switch ((filterType ?? "today").ToLower())
        {
            case "yesterday":
                start = today.AddDays(-1);
                end = today.AddSeconds(-1);
                return true;

            case "lastweek":
                {
                    // Mon–Sun of the previous calendar week
                    int diff = (int)today.DayOfWeek - (int)DayOfWeek.Monday;
                    if (diff < 0) diff += 7;
                    start = today.AddDays(-diff - 7);
                    end = start.AddDays(7).AddSeconds(-1);
                    return true;
                }

            case "lastmonth":
                {
                    // 1st to last day of the previous calendar month
                    var firstOfThisMonth = new DateTime(today.Year, today.Month, 1);
                    start = firstOfThisMonth.AddMonths(-1);
                    end = firstOfThisMonth.AddSeconds(-1);
                    return true;
                }

            case "daterange":
                if (!startDate.HasValue || !endDate.HasValue)
                {
                    start = default;
                    end = default;
                    return false;
                }
                start = startDate.Value.Date;
                end = endDate.Value.Date.AddDays(1).AddSeconds(-1);
                return true;

            default:
                start = today;
                end = today.AddDays(1).AddSeconds(-1);
                return true;
        }
    }

    // Classifies every exit in the period:
    //   pay_time = latest of revalidation_time / validation_time (values before year 2000 are ignored)
    //   NOPAY  = no payment time recorded
    //   CHECK  = payment time is after exit time (data problem)
    //   BEFORE = paid more than @GraceSec seconds before exit
    //   ATEXIT = paid within @GraceSec seconds of exit
    //   visits = how many exits the same plate has in the period (1 when the plate is blank/UNKNOWN)
    private const string ClassifiedCte = @"
        WITH x AS (
            SELECT
                e.id,
                e.car_plate_no,
                e.cardno,
                TRY_CAST(e.entry_time AS datetime)       AS entry_time,
                TRY_CAST(e.exit_time AS datetime)        AS exit_time,
                TRY_CAST(e.paid_amount AS DECIMAL(18,2)) AS paid_amount,
                e.pay_mode,
                e.exit_lane_name,
                COALESCE(t.r, t.v) AS pay_time,
                CASE
                    WHEN e.car_plate_no IS NULL OR LTRIM(RTRIM(e.car_plate_no)) IN ('', 'UNKNOWN') THEN 1
                    ELSE COUNT(*) OVER (PARTITION BY LTRIM(RTRIM(e.car_plate_no)))
                END AS visits
            FROM [AMAAN_PMS].[dbo].[db_tbl_15_car_exited] e WITH (NOLOCK)
            CROSS APPLY (SELECT
                CASE WHEN TRY_CAST(e.validation_time   AS datetime) > '20000101' THEN TRY_CAST(e.validation_time   AS datetime) END AS v,
                CASE WHEN TRY_CAST(e.revalidation_time AS datetime) > '20000101' THEN TRY_CAST(e.revalidation_time AS datetime) END AS r
            ) t
            WHERE e.exit_time IS NOT NULL
              AND e.exit_time >= @StartDate AND e.exit_time <= @EndDate
        ),
        y AS (
            SELECT
                x.*,
                DATEDIFF(SECOND, x.pay_time, x.exit_time) AS gap_sec,
                CASE
                    WHEN x.exit_time IS NULL THEN 'CHECK'
                    WHEN x.pay_time IS NULL THEN 'NOPAY'
                    WHEN DATEDIFF(SECOND, x.pay_time, x.exit_time) < 0 THEN 'CHECK'
                    WHEN DATEDIFF(SECOND, x.pay_time, x.exit_time) > @GraceSec THEN 'BEFORE'
                    ELSE 'ATEXIT'
                END AS category
            FROM x
        )";

    // ─── Models ────────────────────────────────────────────────────────────────
    public class PaymentTimingSummaryModel
    {
        public int paid_before_exit { get; set; }
        public int paid_at_exit { get; set; }
        public int no_payment { get; set; }
        public int data_check { get; set; }
        public int total { get; set; }
    }

    public class PaymentTimingRowModel
    {
        public int id { get; set; }
        public string? car_plate_no { get; set; }
        public string? cardno { get; set; }
        public DateTime? entry_time { get; set; }
        public DateTime? pay_time { get; set; }
        public DateTime? exit_time { get; set; }
        public int? gap_sec { get; set; }
        public string? category { get; set; }
        public decimal? paid_amount { get; set; }
        public string? pay_mode { get; set; }
        public string? exit_lane_name { get; set; }
        public int visits { get; set; }
    }

    public class RepeatedCarModel
    {
        public string? car_plate_no { get; set; }
        public int visits { get; set; }
        public int paid_before_exit { get; set; }
        public int paid_at_exit { get; set; }
        public int no_payment { get; set; }
        public DateTime? first_exit { get; set; }
        public DateTime? last_exit { get; set; }
    }
}         