using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Dapper;
using gym_system.Domain.Enums;
using Microsoft.Data.SqlClient;
using Xunit;

namespace gym_system.Api.Tests;

public sealed partial class CreditReservationSqlTests
{
    private static readonly string DocRoot09 = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../doc"));
    private static string Sql09(string name) => File.ReadAllText(Path.Combine(DocRoot09, "spec/ticket_purchasable/SQL", name + ".sql"))
        .Replace("\r", "");

    // No checkout of IO_gyms. Only the committed installer may seed this disposable namespace.
    private static async Task<string> Installer09()
    {
        using var git = Process.Start(new ProcessStartInfo("git")
        {
            WorkingDirectory = DocRoot09, UseShellExecute = false, RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8,
            ArgumentList = { "show", "HEAD:spec/IO_gyms/06-人工操作與異常處理/sql/03-credit-correction.sql" }
        })!;
        var sql = await git.StandardOutput.ReadToEndAsync();
        await git.WaitForExitAsync();
        Assert.Equal(0, git.ExitCode);
        return sql.Replace("\r", "");
    }

    private static async Task WithCredit09(PaymentState payment, bool late, Func<Fixture, Credit09, Task> check)
    {
        await using var f = new Fixture();
        await f.InitializeAdmission(paymentState: payment, remaining: 2);
        await f.FixAttendance();
        await f.AdvanceToSettlement(1000);
        await f.RunCoordinator();
        if (late) await f.Tickets.CollectOriginal(f.Student, await f.Tickets.OrderId(f.Pass));
        using var db = f.Tickets.Open();
        var target = await db.QuerySingleAsync<int>(
            "SELECT usage_sn FROM dbo.sdt_ticket_usage_log WHERE attendance_sn=@att", new { att = f.Contexts[0].Attendance });
        var lab = new Credit09(db, target, f.Now);
        await lab.Install();
        try { await check(f, lab); }
        finally { await lab.Cleanup(); }
    }

    private sealed class Credit09(SqlConnection db, int target, DateTime time)
    {
        private readonly string suffix = "_" + Guid.NewGuid().ToString("N");
        public SqlConnection Db => db;
        public int Target => target;
        private string Proc => "dbo.gym_credit_correct" + suffix;
        public string Operations => "dbo.credit_correction_operation" + suffix;
        private readonly Dictionary<string, string> hashes = [];

        // Model two original logins without creating server principals or changing any server permission.
        private string Local(string sql)
        {
            foreach (var name in new[] { "credit_correction_operation", "gym_credit_correct", "gym_credit_lookup", "gym_credit_operator" })
                sql = sql.Replace(name, name + suffix);
            return sql.Replace("SYSUTCDATETIME() AT TIME ZONE 'UTC' AT TIME ZONE 'Taipei Standard Time'",
                    FormattableString.Invariant($"'{time:yyyy-MM-ddTHH:mm:ss.fff}'"))
                .Replace("ORIGINAL_LOGIN()", "COALESCE(CONVERT(sysname,SESSION_CONTEXT(N'phase09_actor')),ORIGINAL_LOGIN())");
        }

        private static string Digest(string sql) =>
            Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(sql.Trim())));

        private static string Body(string script) => script.Split("EXEC sys.sp_executesql N'")[1]
            .Split("';\n  SET @changed")[0].Replace("''", "'");

        public async Task Install()
        {
            var batches = Regex.Split(await Installer09(), @"(?im)^GO\s*$");
            var upgrade = Sql09("09-credit-correction-upgrade");
            var previous = batches[2].Trim().Replace("CREATE PROCEDURE", "ALTER PROCEDURE");
            Assert.Equal(previous, Body(Sql09("09-credit-correction-upgrade.rollback")));
            foreach (var body in new[] { batches[1], previous, Body(upgrade) })
            {
                Assert.Contains(Digest(body), upgrade);
                hashes.Add(Digest(body), Digest(Local(body)));
            }
            using var tx = db.BeginTransaction();
            foreach (var batch in batches)
                if (!string.IsNullOrWhiteSpace(batch)) await db.ExecuteAsync(Local(batch), transaction: tx);
            tx.Commit();
        }

        public async Task Cleanup()
        {
            using var tx = db.BeginTransaction();
            await db.ExecuteAsync(Local("""
                DROP PROCEDURE dbo.gym_credit_correct;
                DROP PROCEDURE dbo.gym_credit_lookup;
                DROP TABLE dbo.credit_correction_operation;
                DROP ROLE gym_credit_operator;
                """), transaction: tx);
            tx.Commit();
        }

        public async Task Deploy(bool rollback, string expected, bool preview = false, bool interrupt = false)
        {
            var sql = Sql09("09-credit-correction-upgrade" + (rollback ? ".rollback" : ""));
            foreach (var (original, local) in hashes) sql = sql.Replace(original, local);
            var body = Body(sql);
            sql = Local(sql.Replace(body.Replace("'", "''"), "{procedure}"))
                .Replace("{procedure}", Local(body).Replace("'", "''"));
            Assert.Contains("DECLARE @PreviewOnly bit = 1;", sql);
            if (!preview) sql = sql.Replace("@PreviewOnly bit = 1", "@PreviewOnly bit = 0");
            if (interrupt) sql = sql.Replace("SET @changed=1;", "THROW 51909,'Interrupted after ALTER',1;");
            var result = await db.QuerySingleAsync(sql);
            Assert.Equal(expected, (string)result.deployment_status);
        }

        public Task<dynamic> Call(string mode, Guid operation, int? usage = null, string? action = null) =>
            db.QuerySingleAsync(Proc, new { mode, operation, target = usage, action, reason = "phase09" },
                commandType: System.Data.CommandType.StoredProcedure);

        public async Task Diagnose(string reason, int? usage = null, string action = "Reverse", SqlTransaction? tx = null)
        {
            var sql = Local(Sql09("09-credit-correction-dry-run"));
            Assert.DoesNotMatch(@"(?i)\b(INSERT|DELETE|UPDATE|MERGE|ALTER|CREATE|DROP|TRUNCATE|INTO|EXEC|EXECUTE|UPDLOCK|HOLDLOCK|sp_getapplock)\b", sql);
            var row = await db.QuerySingleAsync(sql.Replace("@target int = NULL", "@target int = @key")
                .Replace("@action varchar(20) = 'Reverse'", "@action varchar(20) = @request"),
                new { key = usage ?? target, request = action }, tx);
            Assert.Equal(reason, (string)row.reason_code);
            Assert.Equal(reason == "Eligible", (bool)row.eligible);
            if (reason == "Eligible")
                Assert.Equal((long)row.expected_before - (int)row.deducted, (long)row.expected_after);
        }

        public Task<string> Snapshot() => db.QuerySingleAsync<string>($"""
            SELECT (SELECT (SELECT * FROM {Operations} ORDER BY operation_id FOR JSON PATH) operations,
              (SELECT * FROM dbo.sdt_ticket_usage_log WHERE attendance_sn=u.attendance_sn ORDER BY usage_sn FOR JSON PATH) history,
              (SELECT * FROM dbo.sdt_ticket_pass WHERE pass_id=u.pass_id FOR JSON PATH) ticket,
              (SELECT * FROM dbo.sdt_profile WHERE sdt_cur_ticket_id=u.pass_id FOR JSON PATH) profile
              FROM dbo.sdt_ticket_usage_log u WHERE u.usage_sn=@target FOR JSON PATH)
            """, new { target });
    }

    [Theory]
    [InlineData(PaymentState.Paid, false)]
    [InlineData(PaymentState.UnPaid, false)]
    [InlineData(PaymentState.UnPaid, true)]
    public Task Credit_09_16_04_06_ShouldDiagnoseWithoutWrites(PaymentState payment, bool late) =>
        WithCredit09(payment, late, async (f, lab) =>
        {
            var before = await lab.Snapshot();
            await lab.Diagnose("Eligible");
            await lab.Diagnose("MissingUsage", -1);
            var other = await f.Tickets.SeedPass(f.Student, await f.Tickets.AddPlan());
            foreach (var (reason, change) in new (string, string)[]
            {
                ("MissingOrder", "UPDATE dbo.sdt_ticket_pass SET orders_sn=-1 WHERE pass_sn=@Sn"),
                ("KeyMismatch", "UPDATE dbo.sdt_ticket_pass SET order_items_sn=@other WHERE pass_sn=@Sn"),
                ("OwnerMismatch", "UPDATE dbo.orders SET orders_buyer_id=@actor WHERE orders_sn=@OrderSn"),
                ("PaymentMismatch", "UPDATE dbo.orders SET orders_overall_payment_state='Cancel' WHERE orders_sn=@OrderSn"),
                ("Expired", "UPDATE dbo.sdt_ticket_pass SET valid_status='Expire' WHERE pass_sn=@Sn"),
                ("Depleted", "UPDATE dbo.sdt_ticket_pass SET credits_remaining=0 WHERE pass_sn=@Sn"),
                ("SuccessorOrNotCurrent", "UPDATE dbo.sdt_profile SET sdt_cur_ticket_id=@next WHERE usr_id=@Student"),
                ("NeedsReview", "UPDATE dbo.sdt_ticket_credit_reservation SET reservation_state='NeedsReview' WHERE pass_sn=@Sn"),
                ("InvalidHistory", "UPDATE dbo.sdt_ticket_usage_log SET rem_credits_snapshot=9 WHERE usage_sn=@Target"),
                ("BalanceConflict", "UPDATE dbo.sdt_ticket_pass SET credits_remaining=credits_total WHERE pass_sn=@Sn")
            })
            {
                using var tx = lab.Db.BeginTransaction();
                Assert.Equal(1, await lab.Db.ExecuteAsync(change, new { f.Pass.Sn, f.Pass.OrderSn, f.Student,
                    other = other.ItemSn, actor = f.Tickets.Marker, next = other.Id, lab.Target }, tx));
                await lab.Diagnose(reason, tx: tx);
                tx.Rollback();
            }
            Assert.Equal(before, await lab.Snapshot());
            Assert.Equal(0, await lab.Db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {lab.Operations}"));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Credit_09_17_06_04_ShouldCorrectAndRestoreOnce(bool late) =>
        WithCredit09(PaymentState.UnPaid, late, async (f, lab) =>
        {
            await lab.Deploy(false, "PREVIEW", preview: true);
            await lab.Deploy(false, "APPLIED");
            await lab.Deploy(false, "SKIP");
            var id = Guid.NewGuid();
            var preview = await lab.Call("Preview", id, lab.Target, "Reverse");
            Assert.Equal(1, (int)preview.expected_before);
            Assert.Equal(2, (int)preview.expected_after);
            var unchanged = await lab.Snapshot();
            await lab.Db.ExecuteAsync("EXEC sys.sp_set_session_context N'phase09_actor',N'other_operator'");
            try
            {
                Assert.Equal(51005, (await Assert.ThrowsAsync<SqlException>(() => lab.Call("Apply", id))).Number);
            }
            finally { await lab.Db.ExecuteAsync("EXEC sys.sp_set_session_context N'phase09_actor',NULL"); }
            Assert.Equal(unchanged, await lab.Snapshot());

            // Force the final write to fail after the ticket, log and profile writes.
            await lab.Db.ExecuteAsync($"ALTER TABLE {lab.Operations} ADD CONSTRAINT CK_{id:N} CHECK(result_sn IS NULL)");
            Assert.Equal(547, (await Assert.ThrowsAsync<SqlException>(() => lab.Call("Apply", id))).Number);
            Assert.Equal(unchanged, await lab.Snapshot());
            await lab.Db.ExecuteAsync($"ALTER TABLE {lab.Operations} DROP CONSTRAINT CK_{id:N}");
            var reverse = (int)(await lab.Call("Apply", id)).result_sn;
            Assert.Equal(reverse, (int)(await lab.Call("Result", id)).result_sn);
            Assert.Equal(reverse, (int)(await lab.Call("Apply", id)).result_sn);
            await lab.Diagnose("RepeatedOrWrongAction");
            await lab.Diagnose("Eligible", reverse, "Consume");
            var restore = Guid.NewGuid();
            await lab.Call("Preview", restore, reverse, "Consume");
            var restored = (int)(await lab.Call("Apply", restore)).result_sn;
            Assert.Equal(restored, (int)(await lab.Call("Apply", restore)).result_sn);
            Assert.Equal(3, await f.UsageCount());
            Assert.Equal(1, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
            Assert.Equal(1, await lab.Db.QuerySingleAsync<int>(
                "SELECT sdt_cur_ticket_remain_count FROM dbo.sdt_profile WHERE usr_id=@Student", new { f.Student }));
            Assert.Equal(late ? "Paid" : "UnPaid", Assert.Single(await f.Tickets.Issuance(f.Student)).ItemState);
            var after = await lab.Snapshot();
            await lab.Deploy(true, "APPLIED");
            await lab.Deploy(true, "SKIP");
            Assert.Equal(restored, (int)(await lab.Call("Result", restore)).result_sn);
            Assert.Equal(after, await lab.Snapshot());
        });

    [Fact]
    public Task Credit_09_17_ShouldRejectDriftAndDepletion() =>
        WithCredit09(PaymentState.UnPaid, false, async (f, lab) =>
        {
            await lab.Deploy(false, "APPLIED");
            var stale = Guid.NewGuid();
            await lab.Call("Preview", stale, lab.Target, "Reverse");
            await f.Tickets.CollectOriginal(f.Student, await f.Tickets.OrderId(f.Pass));
            var paid = await lab.Snapshot();
            Assert.Equal(51014, (await Assert.ThrowsAsync<SqlException>(() => lab.Call("Apply", stale))).Number);
            Assert.Equal(paid, await lab.Snapshot());
            var id = Guid.NewGuid();
            await lab.Call("Preview", id, lab.Target, "Reverse");
            var reverse = (int)(await lab.Call("Apply", id)).result_sn;
            var restore = Guid.NewGuid();
            await lab.Call("Preview", restore, reverse, "Consume");
            Assert.Equal(1, await lab.Db.QuerySingleAsync<int>(
                "UPDATE dbo.sdt_ticket_pass SET credits_remaining=1 WHERE pass_sn=@Sn AND owner_id=@Student; SELECT @@ROWCOUNT;",
                new { f.Pass.Sn, f.Student }));
            var shortBalance = await lab.Snapshot();
            Assert.Equal(51013, (await Assert.ThrowsAsync<SqlException>(() => lab.Call("Apply", restore))).Number);
            Assert.Equal(shortBalance, await lab.Snapshot());
        });
}
