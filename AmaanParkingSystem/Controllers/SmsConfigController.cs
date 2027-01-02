using AmaanParkingSystem.Services;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.RegularExpressions;

namespace AmaanParkingSystem.Services
{
    public static class SmsGateway
    {
        // ── SMS credentials (hard coded) ──
        public const string ApiUrl = "https://isms.celcomafrica.com/api/services/sendsms/";
        public const string ApiKey = "e41fb592d9bb169eab4f2ad1adac602c";
        public const string PartnerId = "1734";
        public const string ShortCode = "AMAAN-PMS";

        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };

        /// <summary>07.. / 01.. / +254.. to 2547.. / 2541..; null if invalid.</summary>
        public static string? Normalize(string? mobile)
        {
            var d = Regex.Replace(mobile ?? "", @"\D", "");
            if (d.Length == 10 && d[0] == '0') d = "254" + d.Substring(1);
            else if (d.Length == 9 && (d[0] == '7' || d[0] == '1')) d = "254" + d;
            return d.Length == 12 && d.StartsWith("254") ? d : null;
        }

        public static async Task<(bool ok, string response)> SendAsync(string mobile, string message)
        {
            try
            {
                var res = await Http.PostAsJsonAsync(ApiUrl, new Dictionary<string, string>
                {
                    ["apikey"] = ApiKey,
                    ["partnerID"] = PartnerId,
                    ["shortcode"] = ShortCode,
                    ["mobile"] = mobile,
                    ["message"] = message
                });
                var body = await res.Content.ReadAsStringAsync();
                // the gateway spells it "respose-code" in some replies
                bool ok = res.IsSuccessStatusCode && Regex.IsMatch(body, "respon?se-code\"\\s*:\\s*\"?200\\b");
                return (ok, $"HTTP {(int)res.StatusCode}: {body}");
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }
    }

    /// <summary>Sends an SMS for each new validation / revalidation transaction with a mobile number.</summary>
    public class SmsNotificationService : BackgroundService
    {
        private readonly IConnectionStringService _connStr;
        private readonly ILogger<SmsNotificationService> _logger;
        private int? _startId;   // transactions up to this id are never texted

        public bool AutoSend { get; set; } = true;   // resets to OFF on restart

        public SmsNotificationService(IConnectionStringService connStr, ILogger<SmsNotificationService> logger)
        {
            _connStr = connStr;
            _logger = logger;
        }

        public const string EnsureTableSql = @"
            IF OBJECT_ID('dbo.db_tbl_31_sms_log') IS NULL
            CREATE TABLE dbo.db_tbl_31_sms_log(
                id INT IDENTITY(1,1) PRIMARY KEY,
                transaction_ref INT NULL,
                mobile NVARCHAR(20) NULL,
                message NVARCHAR(500) NULL,
                status NVARCHAR(20) NULL,
                response NVARCHAR(1000) NULL,
                created_on DATETIME NOT NULL DEFAULT GETDATE());";

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await CheckAsync(); }
                catch (Exception ex) { _logger.LogError("[SMS] {Message}", ex.Message); }
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            }
        }

        private async Task CheckAsync()
        {
            var cs = _connStr.GetConnectionString();
            if (string.IsNullOrEmpty(cs)) return;   // loaded on the first web request

            using var conn = new SqlConnection(cs);
            await conn.ExecuteAsync(EnsureTableSql);

            if (_startId == null || !AutoSend)
            {
                _startId = await conn.ExecuteScalarAsync<int>(
                    "SELECT ISNULL(MAX(id),0) FROM dbo.db_tbl_19_transactions");
                return;
            }

            var rows = await conn.QueryAsync<SmsTransaction>(@"
                SELECT t.id, t.transaction_id, t.car_plate_no, t.cardno, t.transaction_type, t.paidamount,
                       t.validation_time, t.revalidation_time, t.mpesa_receipt_number, t.Mpesa_Mobile_number,
                       ISNULL(TRY_CONVERT(decimal(18,2), t.convenience_fee), 0) AS convenience_fee
                FROM dbo.db_tbl_19_transactions t
                WHERE t.id > @StartId
                  AND t.transaction_type IN ('Validation','Revalidation')
                  AND t.transaction_status = 'Completed'
                  AND ISNULL(LTRIM(RTRIM(t.Mpesa_Mobile_number)),'') <> ''
                  AND NOT EXISTS (SELECT 1 FROM dbo.db_tbl_31_sms_log l WHERE l.transaction_ref = t.id)
                ORDER BY t.id;", new { StartId = _startId });

            foreach (var t in rows)
            {
                if (!AutoSend) return;

                var mobile = SmsGateway.Normalize(t.Mpesa_Mobile_number);
                var plate = string.IsNullOrWhiteSpace(t.car_plate_no) ? t.cardno : t.car_plate_no;
                var message = BuildMessage(plate, (t.paidamount ?? 0) + t.convenience_fee);   // what the customer actually paid

                // logged BEFORE sending, so a failure can never cause repeat sends
                var logId = await conn.ExecuteScalarAsync<int>(@"
                    INSERT INTO dbo.db_tbl_31_sms_log(transaction_ref, mobile, message, status)
                    VALUES (@Ref, @Mobile, @Message, 'Sending');
                    SELECT CAST(SCOPE_IDENTITY() AS INT);",
                    new { Ref = t.id, Mobile = mobile ?? t.Mpesa_Mobile_number, Message = message });

                var (ok, response) = mobile == null
                    ? (false, "Invalid mobile number")
                    : await SmsGateway.SendAsync(mobile, message);

                await conn.ExecuteAsync(
                    "UPDATE dbo.db_tbl_31_sms_log SET status = @Status, response = LEFT(@Response, 1000) WHERE id = @Id",
                    new { Status = ok ? "Sent" : "Failed", Response = response, Id = logId });
            }
        }

        public static string BuildMessage(string? plate, decimal amount) =>
            "Greetings from Aman PMS!\n\n" +
            $"vehicle {plate} is VALIDATED. Received: KES {amount.ToString("0.00", CultureInfo.InvariantCulture)}. " +
            "Exit within 15 minutes.\n\n" +
            "Thank you!\naman-pms.com";

        private class SmsTransaction
        {
            public int id { get; set; }
            public string? transaction_id { get; set; }
            public string? car_plate_no { get; set; }
            public string? cardno { get; set; }
            public string? transaction_type { get; set; }
            public decimal? paidamount { get; set; }
            public decimal convenience_fee { get; set; }
            public DateTime? validation_time { get; set; }
            public DateTime? revalidation_time { get; set; }
            public string? mpesa_receipt_number { get; set; }
            public string? Mpesa_Mobile_number { get; set; }
        }
    }
}

namespace AmaanParkingSystem.Controllers
{
    public class SmsConfigController : BaseController
    {
        private readonly SmsNotificationService _sms;

        public SmsConfigController(SmsNotificationService sms) => _sms = sms;

        public IActionResult Index() => View();

        private bool IsOperator => string.Equals(HttpContext.Session.GetString("OperatorType"),
            "OPERATOR", StringComparison.OrdinalIgnoreCase);

        [HttpGet]
        public async Task<IActionResult> GetStatus()
        {
            try
            {
                using var conn = new SqlConnection(GetDynamicConnectionString());
                await conn.ExecuteAsync(SmsNotificationService.EnsureTableSql);
                return Json(new
                {
                    success = true,
                    autoSend = _sms.AutoSend,
                    apiUrl = SmsGateway.ApiUrl,
                    partnerId = SmsGateway.PartnerId,
                    shortCode = SmsGateway.ShortCode,
                    apiKey = "••••" + SmsGateway.ApiKey[^4..]
                });
            }
            catch (Exception ex)
            {
                return Json(new { success = false, message = ex.Message });
            }
        }

        [HttpGet]
        public async Task<IActionResult> Records(string startDate, string endDate, string? search)
        {
            if (!ReportExport.TryRange(startDate, endDate, out var start, out var end))
                return Json(new { success = false, message = "Please select a valid date range." });

            try
            {
                var rows = await GetLogAsync(start, end, search);
                return Json(new
                {
                    success = true,
                    rows = rows.Select(r => new
                    {
                        time = r.CreatedOn.ToString("dd-MM-yyyy HH:mm:ss", CultureInfo.InvariantCulture),
                        mobile = r.Mobile,
                        message = r.Message,
                        status = r.Status,
                        response = r.Response
                    })
                });
            }
            catch (Exception ex)
            {
                return Json(new { success = false, message = ex.Message });
            }
        }

        [HttpGet]
        public async Task<IActionResult> Export(string startDate, string endDate, string? search)
        {
            if (!ReportExport.TryRange(startDate, endDate, out var start, out var end))
                return BadRequest("Please select a valid date range.");

            var rows = await GetLogAsync(start, end, search);
            var file = ReportExport.Build("SMS",
                new[] { "Date & Time", "Mobile", "Message", "Status", "Gateway Response" },
                rows.Select(r => new object?[] { r.CreatedOn, r.Mobile, r.Message, r.Status, r.Response }));

            return File(file, ReportExport.ContentType, $"SMS_{start:yyyyMMdd}_{end:yyyyMMdd}.xlsx");
        }

        private async Task<List<SmsLogRow>> GetLogAsync(DateTime start, DateTime end, string? search)
        {
            using var conn = new SqlConnection(GetDynamicConnectionString());
            await conn.ExecuteAsync(SmsNotificationService.EnsureTableSql);

            // numbers are stored as 2547..., so a search typed as 07... must match too
            var text = (search ?? "").Trim();
            var local = Regex.IsMatch(text, @"^0[17]\d*$") ? "%254" + text.Substring(1) + "%" : null;

            return (await conn.QueryAsync<SmsLogRow>(@"
                SELECT created_on AS CreatedOn, mobile AS Mobile, message AS Message,
                       status AS Status, response AS Response
                FROM dbo.db_tbl_31_sms_log
                WHERE created_on >= @from AND created_on < @to
                  AND (@like IS NULL OR mobile LIKE @like OR message LIKE @like OR mobile LIKE @local)
                ORDER BY id DESC",
                new { from = start, to = end.AddDays(1), like = ReportExport.Like(search), local },
                commandTimeout: 120)).ToList();
        }

        public class SmsLogRow
        {
            public DateTime CreatedOn { get; set; }
            public string? Mobile { get; set; }
            public string? Message { get; set; }
            public string? Status { get; set; }
            public string? Response { get; set; }
        }

        [HttpPost]
        public IActionResult SetAutoSend(bool on)
        {
            if (IsOperator()) return Json(new { success = false, message = "Access denied." });
            _sms.AutoSend = on;
            return Json(new { success = true, message = on ? "Auto SMS ON" : "Auto SMS OFF" });
        }

        [HttpPost]
        public async Task<IActionResult> SendTest(string mobile, string message)
        {
            if (IsOperator()) return Json(new { success = false, message = "Access denied." });

            var number = SmsGateway.Normalize(mobile);
            if (number == null || string.IsNullOrWhiteSpace(message))
                return Json(new { success = false, message = "Enter a valid mobile number and a message." });

            var (ok, response) = await SmsGateway.SendAsync(number, message);

            try
            {
                using var conn = new SqlConnection(GetDynamicConnectionString());
                await conn.ExecuteAsync(SmsNotificationService.EnsureTableSql);
                await conn.ExecuteAsync(@"
                    INSERT INTO dbo.db_tbl_31_sms_log(mobile, message, status, response)
                    VALUES (@number, LEFT(@message, 500), @status, LEFT(@response, 1000))",
                    new { number, message, status = ok ? "Sent" : "Failed", response });
            }
            catch { /* the test result matters more than the log */ }

            return Json(new { success = ok, message = ok ? "SMS sent" : "SMS failed", response });
        }
    }
}