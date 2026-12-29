using Dapper;
using gym_system.Domain.Entities.Members;
using gym_system.Domain.Entities.Tickets;
using gym_system.Domain.Enums;
using gym_system.Domain.Exceptions;
using gym_system.Domain.Repositories;
using gym_system.Infrastructures.Connections;
using Microsoft.Data.SqlClient;

namespace gym_system.Infrastructures
{
    internal sealed class SqlTicketPassRepository : ITicketPassRepository
    {
        private readonly ISqlSession _session;

        public SqlTicketPassRepository(ISqlSession session)
        {
            _session = session;
        }

        public async Task<IReadOnlyList<TicketPassPersistenceResult>> AddRangeAsync(
            IReadOnlyList<TicketPass> passes,
            OrderPersistenceResult orderPersistence,
            CancellationToken ct)
        {
            var results = new List<TicketPassPersistenceResult>(passes.Count);
            foreach (var pass in passes)
            {
                var item = orderPersistence.Items.First(x => x.ClientItemId == pass.OrderItemId);
                var row = await InsertAsync(pass, orderPersistence.OrderSn, item.OrderItemSn, ct);
                results.Add(new TicketPassPersistenceResult
                {
                    ClientPassId = pass.Id,
                    OwnerId = pass.OwnerId,
                    PassSn = row.pass_sn,
                    PassId = row.pass_id
                });
            }

            return results;
        }

        public async Task<RenewalSourcePass?> FindLatestRenewalSourceAsync(
            string ownerId,
            string familyCode,
            bool acquireLock,
            CancellationToken ct)
        {
            var lockHint = acquireLock ? " WITH (UPDLOCK, HOLDLOCK)" : string.Empty;
            var sql = $$"""
                SELECT TOP (1)
                    p.pass_sn,
                    k.ticket_plan_family_code,
                    p.valid_status,
                    p.valid_sdate,
                    p.valid_edate,
                    p.ended_at,
                    p.end_reason,
                    CAST(CASE WHEN EXISTS
                    (
                        SELECT 1
                        FROM dbo.sdt_ticket_pass AS child
                        WHERE child.renewed_from_pass_sn = p.pass_sn
                          AND child.valid_status <> 'Cancelled'
                    ) THEN 1 ELSE 0 END AS bit) AS has_non_cancelled_renewal,
                    CAST(CASE WHEN EXISTS
                    (
                        SELECT 1
                        FROM dbo.sdt_ticket_pass AS child
                        WHERE child.renewed_from_pass_sn = p.pass_sn
                          AND child.valid_status = 'Cancelled'
                    ) THEN 1 ELSE 0 END AS bit) AS has_cancelled_renewal,
                    (
                        SELECT MAX(child.ended_at)
                        FROM dbo.sdt_ticket_pass AS child
                        WHERE child.renewed_from_pass_sn = p.pass_sn
                          AND child.valid_status = 'Cancelled'
                    ) AS last_cancelled_renewal_at
                FROM dbo.sdt_ticket_pass AS p{{lockHint}}
                INNER JOIN dbo.order_items AS i
                    ON i.order_items_sn = p.order_items_sn
                    AND i.orders_sn = p.orders_sn
                INNER JOIN dbo.orders AS o
                    ON o.orders_sn = p.orders_sn
                INNER JOIN dbo.ticket_plan_kind AS k
                    ON k.ticket_plan_kind_code = p.ticket_plan_kind_code
                WHERE p.owner_id = @ownerId
                  AND o.orders_overall_payment_state IN ('Paid', 'UnPaid')
                  AND i.order_items_payment_state IN ('Paid', 'UnPaid')
                  AND o.orders_overall_payment_state = i.order_items_payment_state
                  AND p.valid_status IN ('Active', 'Expire', 'Depleted')
                  AND p.valid_sdate IS NOT NULL
                  AND k.ticket_plan_family_code = @familyCode
                ORDER BY p.valid_sdate DESC, p.pass_sn DESC;
                """;

            var row = await _session.Connection.QueryFirstOrDefaultAsync<RenewalSourcePassRow>(
                new CommandDefinition(
                    sql,
                    new { ownerId, familyCode },
                    transaction: _session.Transaction,
                    cancellationToken: ct));

            if (row is null || string.IsNullOrWhiteSpace(row.ticket_plan_family_code))
            {
                return null;
            }

            return new RenewalSourcePass
            {
                PassSn = row.pass_sn,
                FamilyCode = row.ticket_plan_family_code,
                ValidStatus = Enum.Parse<TicketValidStatus>(row.valid_status, ignoreCase: true),
                ValidStartDate = row.valid_sdate is null
                    ? null
                    : DateOnly.FromDateTime(row.valid_sdate.Value),
                ValidEndDate = row.valid_edate is null
                    ? null
                    : DateOnly.FromDateTime(row.valid_edate.Value),
                EndedAt = row.ended_at,
                EndReason = string.IsNullOrWhiteSpace(row.end_reason)
                    ? null
                    : Enum.Parse<TicketEndReason>(row.end_reason, ignoreCase: true),
                HasNonCancelledRenewal = row.has_non_cancelled_renewal,
                HasCancelledRenewal = row.has_cancelled_renewal,
                LastCancelledRenewalAt = row.last_cancelled_renewal_at
            };
        }

        public async Task<bool> HasQueuedPassAsync(string ownerId, CancellationToken ct)
        {
            const string sql = """
                SELECT CAST(CASE WHEN EXISTS
                (
                    SELECT 1
                    FROM dbo.sdt_ticket_pass AS p
                    INNER JOIN dbo.order_items AS i
                        ON i.order_items_sn = p.order_items_sn
                        AND i.orders_sn = p.orders_sn
                    INNER JOIN dbo.orders AS o
                        ON o.orders_sn = p.orders_sn
                    INNER JOIN dbo.ticket_plan_kind AS k
                        ON k.ticket_plan_kind_code = p.ticket_plan_kind_code
                    WHERE p.owner_id = @ownerId
                      AND p.valid_status = 'UnActive'
                      AND o.orders_overall_payment_state IN ('Paid', 'UnPaid')
                      AND i.order_items_payment_state IN ('Paid', 'UnPaid')
                      AND o.orders_overall_payment_state = i.order_items_payment_state
                      AND p.ticket_plan_kind_code <> 'SINGLE'
                ) THEN 1 ELSE 0 END AS bit);
                """;

            return await _session.Connection.ExecuteScalarAsync<bool>(
                new CommandDefinition(
                    sql,
                    new { ownerId },
                    transaction: _session.Transaction,
                    cancellationToken: ct));
        }

        public async Task LockOwnerAsync(string ownerId, CancellationToken ct)
        {
            const string sql = """
                SELECT usr_id
                FROM dbo.sdt_profile WITH (UPDLOCK, HOLDLOCK)
                WHERE usr_id = @ownerId;
                """;
            var lockedOwnerId = await _session.Connection.QuerySingleOrDefaultAsync<string>(
                new CommandDefinition(
                    sql,
                    new { ownerId },
                    transaction: _session.Transaction,
                    cancellationToken: ct));
            if (lockedOwnerId is null)
            {
                throw new InvalidOperationException("學生沒有 Profile");
            }
        }

        public async Task<CancelledTicketPassResult?> CancelQueuedRenewalAsync(
            string passId,
            DateTime cancelledAt,
            string operatorId,
            CancellationToken ct)
        {
            const string findOwnerSql = """
                SELECT owner_id
                FROM dbo.sdt_ticket_pass
                WHERE pass_id = @passId;
                """;
            var ownerId = await _session.Connection.QuerySingleOrDefaultAsync<string>(
                new CommandDefinition(
                    findOwnerSql,
                    new { passId },
                    transaction: _session.Transaction,
                    cancellationToken: ct));
            if (ownerId is null)
            {
                return null;
            }

            await LockOwnerAsync(ownerId, ct);

            const string findSql = """
                SELECT
                    p.pass_sn,
                    p.pass_id,
                    p.owner_id,
                    p.renewed_from_pass_sn,
                    p.ticket_plan_kind_type,
                    p.valid_status,
                    p.credits_total,
                    p.credits_remaining
                FROM dbo.sdt_ticket_pass AS p WITH (UPDLOCK, HOLDLOCK)
                WHERE p.pass_id = @passId;
                """;
            var row = await _session.Connection.QuerySingleOrDefaultAsync<CancellablePassRow>(
                new CommandDefinition(
                    findSql,
                    new { passId },
                    transaction: _session.Transaction,
                    cancellationToken: ct));
            if (row is null)
            {
                return null;
            }

            const string paidSql = """
                SELECT COUNT(*) FROM dbo.sdt_ticket_pass p
                INNER JOIN dbo.order_items i ON i.order_items_sn=p.order_items_sn AND i.orders_sn=p.orders_sn
                INNER JOIN dbo.orders o ON o.orders_sn=p.orders_sn
                WHERE p.pass_sn=@sn AND p.owner_id=@ownerId AND o.orders_buyer_id=@ownerId
                  AND o.orders_overall_payment_state='Paid' AND i.order_items_payment_state='Paid'
                """;
            if (await _session.Connection.ExecuteScalarAsync<int>(new CommandDefinition(paidSql,
                new { sn = row.pass_sn, ownerId }, _session.Transaction, cancellationToken: ct)) != 1)
                throw new InvalidOperationException("僅已付款續約票可單張取消");

            if (row.renewed_from_pass_sn is null)
            {
                throw new InvalidOperationException("只有續約票可以取消");
            }

            const string lockSourceSql = """
                SELECT pass_sn
                FROM dbo.sdt_ticket_pass WITH (UPDLOCK, HOLDLOCK)
                WHERE pass_sn = @sourcePassSn;
                """;
            var sourcePassSn = await _session.Connection.QuerySingleOrDefaultAsync<int?>(
                new CommandDefinition(
                    lockSourceSql,
                    new { sourcePassSn = row.renewed_from_pass_sn.Value },
                    transaction: _session.Transaction,
                    cancellationToken: ct));
            if (sourcePassSn is null)
            {
                throw new InvalidOperationException("續約來源票不存在");
            }

            if (!row.valid_status.Equals("UnActive", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("只有尚未啟用的續約票可以取消");
            }

            if (row.ticket_plan_kind_type.Equals("PACK", StringComparison.OrdinalIgnoreCase)
                && row.credits_remaining != row.credits_total)
            {
                throw new InvalidOperationException("已使用的續約票不能取消");
            }

            const string cancelSql = """
                UPDATE dbo.sdt_ticket_pass
                SET valid_status = 'Cancelled',
                    ended_at = @cancelledAt,
                    end_reason = 'Cancelled',
                    update_dt = @cancelledAt,
                    update_pn = @operatorId
                WHERE pass_sn = @passSn
                  AND valid_status = 'UnActive';
                """;
            var affected = await _session.Connection.ExecuteAsync(
                new CommandDefinition(
                    cancelSql,
                    new { passSn = row.pass_sn, cancelledAt, operatorId },
                    transaction: _session.Transaction,
                    cancellationToken: ct));
            if (affected != 1)
            {
                throw new InvalidOperationException("票券狀態已變更，請重新整理");
            }

            return new CancelledTicketPassResult
            {
                PassId = row.pass_id,
                OwnerId = row.owner_id,
                SourcePassSn = row.renewed_from_pass_sn.Value
            };
        }

        public async Task<CurrentTicketSnapshot?> ReconcileCurrentAsync(
            string ownerId,
            DateOnly today,
            DateTime updatedAt,
            string operatorId,
            CancellationToken ct)
        {
            await LockOwnerAsync(ownerId, ct);
            return await ReconcileCoreAsync(ownerId, today, updatedAt, operatorId, false, ct);
        }

        public Task<CurrentTicketSnapshot?> ReconcileLockedAsync(string ownerId, DateOnly today,
            DateTime updatedAt, string operatorId, CancellationToken ct) =>
            ReconcileCoreAsync(ownerId, today, updatedAt, operatorId, true, ct);

        private async Task<CurrentTicketSnapshot?> ReconcileCoreAsync(string ownerId, DateOnly today,
            DateTime updatedAt, string operatorId, bool alreadyLocked, CancellationToken ct)
        {
            var todayDate = today.ToDateTime(TimeOnly.MinValue);
            const string activeSql = """
                SELECT
                    p.pass_sn,
                    p.pass_id,
                    p.ticket_plan_kind_code,
                    k.ticket_plan_family_code,
                    p.ticket_plan_kind_type,
                    p.valid_status,
                    p.valid_edate,
                    p.credits_remaining,
                    p.ended_at,
                    p.end_reason
                FROM dbo.sdt_ticket_pass AS p
                INNER JOIN dbo.order_items AS i
                    ON i.order_items_sn = p.order_items_sn
                    AND i.orders_sn = p.orders_sn
                INNER JOIN dbo.orders AS o
                    ON o.orders_sn = p.orders_sn
                INNER JOIN dbo.ticket_plan_kind AS k
                    ON k.ticket_plan_kind_code = p.ticket_plan_kind_code
                WHERE p.owner_id = @ownerId
                    AND p.valid_status = 'Active'
                    AND o.orders_overall_payment_state IN ('Paid', 'UnPaid')
                    AND i.order_items_payment_state IN ('Paid', 'UnPaid')
                    AND o.orders_overall_payment_state = i.order_items_payment_state
                ORDER BY p.pass_sn;
                """;

            var activeRows = (await _session.Connection.QueryAsync<ActiveLifecycleRow>(
                new CommandDefinition(
                    activeSql,
                    new { ownerId },
                    transaction: _session.Transaction,
                    cancellationToken: ct))).AsList();
            if (activeRows.Count > 1)
            {
                throw new InvalidOperationException($"學生 {ownerId} 同時存在多張 Active 票券");
            }

            int? justEndedPassSn = null;
            if (activeRows.Count == 1)
            {
                var active = activeRows[0];
                string? endReason = null;
                DateTime? endedAt = null;
                if (active.ticket_plan_kind_type.Equals("PACK", StringComparison.OrdinalIgnoreCase)
                    && active.credits_remaining <= 0)
                {
                    if (active.ended_at is null)
                    {
                        throw new InvalidOperationException("堂票已用完但缺少實際用完時間");
                    }

                    endReason = TicketEndReason.Depleted.ToString();
                    endedAt = active.ended_at;
                }
                else if (active.valid_edate is not null && active.valid_edate.Value.Date < todayDate)
                {
                    endReason = TicketEndReason.Expire.ToString();
                    endedAt = active.valid_edate.Value.Date;
                }

                if (endReason is not null)
                {
                    const string closeSql = """
                        UPDATE dbo.sdt_ticket_pass
                        SET valid_status = @endReason,
                            ended_at = @endedAt,
                            end_reason = @endReason,
                            update_dt = @updatedAt,
                            update_pn = @operatorId
                        WHERE pass_sn = @passSn
                          AND valid_status = 'Active';
                        """;
                    var affected = await _session.Connection.ExecuteAsync(
                        new CommandDefinition(
                            closeSql,
                            new
                            {
                                passSn = active.pass_sn,
                                endReason,
                                endedAt,
                                updatedAt,
                                operatorId
                            },
                            transaction: _session.Transaction,
                            cancellationToken: ct));
                    if (affected != 1)
                    {
                        throw new InvalidOperationException("票券結束狀態更新失敗");
                    }

                    justEndedPassSn = active.pass_sn;
                    activeRows.Clear();
                }
                else if (IsSingle(active.ticket_plan_kind_code))
                {
                    var next = await FindNextActivatablePassAsync(
                        ownerId,
                        today,
                        todayDate,
                        justEndedPassSn,
                        updatedAt,
                        operatorId,
                        includeSingle: false,
                        ct, alreadyLocked);
                    if (next is not null)
                    {
                        const string yieldSingleSql = """
                            UPDATE dbo.sdt_ticket_pass
                            SET valid_status = 'UnActive',
                                valid_sdate = NULL,
                                valid_edate = NULL,
                                update_dt = @updatedAt,
                                update_pn = @operatorId
                            WHERE pass_sn = @passSn
                              AND valid_status = 'Active';
                            """;
                        var yielded = await _session.Connection.ExecuteAsync(
                            new CommandDefinition(
                                yieldSingleSql,
                                new
                                {
                                    passSn = active.pass_sn,
                                    updatedAt,
                                    operatorId
                                },
                                transaction: _session.Transaction,
                                cancellationToken: ct));
                        if (yielded != 1)
                        {
                            throw new InvalidOperationException("單次票讓位失敗");
                        }

                        await ActivatePassAsync(next, updatedAt, operatorId, ct);
                        activeRows.Clear();
                        activeRows.Add(active);
                    }
                }
            }

            // B may have already exhausted the projected pass in a separate transaction.
            if (activeRows.Count == 0 && justEndedPassSn is null)
            {
                const string depletedSql = """
                    SELECT p.pass_sn
                    FROM dbo.sdt_profile AS s
                    INNER JOIN dbo.sdt_ticket_pass AS p
                        ON p.owner_id = s.usr_id AND p.pass_id = s.sdt_cur_ticket_id
                    INNER JOIN dbo.order_items AS i
                        ON i.order_items_sn = p.order_items_sn AND i.orders_sn = p.orders_sn
                    INNER JOIN dbo.orders AS o ON o.orders_sn = p.orders_sn
                    WHERE s.usr_id = @ownerId AND p.valid_status = 'Depleted'
                      AND o.orders_overall_payment_state IN ('Paid', 'UnPaid')
                      AND i.order_items_payment_state IN ('Paid', 'UnPaid')
                      AND o.orders_overall_payment_state = i.order_items_payment_state;
                    """;
                justEndedPassSn = await _session.Connection.QuerySingleOrDefaultAsync<int?>(
                    new CommandDefinition(depletedSql, new { ownerId }, transaction: _session.Transaction,
                        cancellationToken: ct));
            }

            while (activeRows.Count == 0)
            {
                var next = await FindNextActivatablePassAsync(
                    ownerId,
                    today,
                    todayDate,
                    justEndedPassSn,
                    updatedAt,
                    operatorId,
                    includeSingle: true,
                    ct, alreadyLocked);
                if (next is not null)
                {
                    await ActivatePassAsync(next, updatedAt, operatorId, ct);

                    break;
                }

                break;
            }

            const string currentSql = """
                SELECT TOP (1)
                    p.pass_id,
                    i.order_items_payment_state,
                    p.ticket_plan_kind_code,
                    p.ticket_plan_kind_type,
                    p.valid_status,
                    p.valid_sdate,
                    p.valid_edate,
                    p.credits_remaining
                FROM dbo.sdt_ticket_pass AS p
                INNER JOIN dbo.order_items AS i
                    ON i.order_items_sn = p.order_items_sn
                    AND i.orders_sn = p.orders_sn
                INNER JOIN dbo.orders AS o
                    ON o.orders_sn = p.orders_sn
                WHERE p.owner_id = @ownerId
                    AND p.valid_status = 'Active'
                    AND o.orders_overall_payment_state IN ('Paid', 'UnPaid')
                    AND i.order_items_payment_state IN ('Paid', 'UnPaid')
                    AND o.orders_overall_payment_state = i.order_items_payment_state
                    AND o.orders_create_dt <= @updatedAt
                ORDER BY o.orders_create_dt ASC, p.pass_sn ASC;
                """;

            var current = await _session.Connection.QueryFirstOrDefaultAsync<ActivePassRow>(
                new CommandDefinition(
                    currentSql,
                    new { ownerId, updatedAt },
                    transaction: _session.Transaction,
                    cancellationToken: ct));

            return current is null
                ? null
                : new CurrentTicketSnapshot
                {
                    TicketId = current.pass_id,
                    PlanCode = current.ticket_plan_kind_code,
                    TicketStartDate = current.valid_sdate is null
                        ? null : DateOnly.FromDateTime(current.valid_sdate.Value),
                    TicketType = current.ticket_plan_kind_type,
                    TicketValidState = current.valid_status,
                    TicketPaymentState = current.order_items_payment_state,
                    TicketRemainCount = current.ticket_plan_kind_type.Equals("PACK", StringComparison.OrdinalIgnoreCase)
                        ? current.credits_remaining
                        : null,
                    TicketExpireDate = current.valid_edate is null
                        ? null
                        : DateOnly.FromDateTime(current.valid_edate.Value),
                    UpdatedAt = updatedAt
                };
        }

        // Preview treats the fixed last credit as depleted today without changing any ticket.
        internal static async Task<List<QueuedPassRow>> ReadCandidatesAsync(
            ISqlSession session, string ownerId, DateTime now, int? justEndedPassSn,
            bool includeSingle, int? pendingDepletion, CancellationToken ct, bool alreadyLocked = false)
        {
            var hint = alreadyLocked ? string.Empty : " WITH (UPDLOCK, HOLDLOCK)";
            var nextSql = $"""
                SELECT
                    p.pass_sn,
                    p.ticket_plan_kind_code,
                    k.ticket_plan_family_code,
                    p.renewed_from_pass_sn,
                    k.ticket_plan_kind_default_expire_days,
                    o.orders_create_dt,
                    source.valid_status AS source_valid_status,
                    source.valid_edate AS source_valid_edate,
                    source.ended_at AS source_ended_at,
                    source.end_reason AS source_end_reason
                FROM dbo.sdt_ticket_pass AS p{hint}
                INNER JOIN dbo.order_items AS i
                    ON i.order_items_sn = p.order_items_sn
                    AND i.orders_sn = p.orders_sn
                INNER JOIN dbo.orders AS o
                    ON o.orders_sn = p.orders_sn
                INNER JOIN dbo.ticket_plan_kind AS k
                    ON k.ticket_plan_kind_code = p.ticket_plan_kind_code
                LEFT JOIN dbo.sdt_ticket_pass AS source
                    ON source.pass_sn = p.renewed_from_pass_sn AND source.owner_id = p.owner_id
                WHERE p.owner_id = @ownerId
                  AND p.valid_status = 'UnActive'
                  AND o.orders_create_dt <= @now
                  AND (p.ticket_plan_kind_type = 'M_PASS'
                       OR (p.ticket_plan_kind_type = 'PACK' AND p.credits_remaining > 0))
                  AND o.orders_overall_payment_state IN ('Paid', 'UnPaid')
                  AND i.order_items_payment_state IN ('Paid', 'UnPaid')
                  AND o.orders_overall_payment_state = i.order_items_payment_state
                  AND (@includeSingle = 1 OR p.ticket_plan_kind_code <> 'SINGLE')
                  AND
                  (
                      p.renewed_from_pass_sn IS NULL
                      OR source.valid_status IN ('Expire', 'Depleted')
                      OR (source.pass_sn = @pendingDepletion AND source.valid_status = 'Active')
                  )
                ORDER BY
                    CASE
                        WHEN p.ticket_plan_kind_code = 'SINGLE' THEN 1
                        ELSE 0
                    END,
                    CASE
                        WHEN @justEndedPassSn IS NOT NULL
                             AND p.renewed_from_pass_sn = @justEndedPassSn THEN 0
                        WHEN p.renewed_from_pass_sn IS NOT NULL THEN 1
                        ELSE 2
                    END,
                    o.orders_create_dt ASC,
                    p.pass_sn ASC;
                """;
            return (await session.Connection.QueryAsync<QueuedPassRow>(new CommandDefinition(
                nextSql, new { ownerId, now, justEndedPassSn, includeSingle, pendingDepletion },
                transaction: session.Transaction, cancellationToken: ct))).AsList();
        }

        private async Task<QueuedPassActivation?> FindNextActivatablePassAsync(
            string ownerId,
            DateOnly today,
            DateTime todayDate,
            int? justEndedPassSn,
            DateTime updatedAt,
            string operatorId,
            bool includeSingle,
            CancellationToken ct, bool alreadyLocked)
        {
            while (true)
            {
                var candidates = await ReadCandidatesAsync(_session, ownerId, updatedAt,
                    justEndedPassSn, includeSingle, null, ct, alreadyLocked);
                if (candidates.Count == 0)
                {
                    return null;
                }

                foreach (var next in candidates)
                {
                    var isSingle = IsSingle(next.ticket_plan_kind_code);
                    var activationDate = next.ActivationDate(today);
                    if (activationDate > today) continue;

                    DateTime? validStartDate = isSingle
                        ? null
                        : activationDate.ToDateTime(TimeOnly.MinValue);
                    DateTime? validEndDate = isSingle
                        ? null
                        : next.ticket_plan_kind_default_expire_days is int expireDays && expireDays > 0
                            ? TicketActivationSchedule.GetEndDate(activationDate, expireDays)
                                .ToDateTime(TimeOnly.MinValue)
                            : throw new InvalidOperationException("非單次票方案缺少有效天數");

                    if (validEndDate is not null && validEndDate.Value.Date < todayDate)
                    {
                        const string expireQueuedSql = """
                            UPDATE dbo.sdt_ticket_pass
                            SET valid_status = 'Expire',
                                valid_sdate = @validStartDate,
                                valid_edate = @validEndDate,
                                ended_at = @validEndDate,
                                end_reason = 'Expire',
                                update_dt = @updatedAt,
                                update_pn = @operatorId
                            WHERE pass_sn = @passSn
                              AND valid_status = 'UnActive';
                            """;
                        var expired = await _session.Connection.ExecuteAsync(
                            new CommandDefinition(
                                expireQueuedSql,
                                new
                                {
                                    passSn = next.pass_sn,
                                    validStartDate,
                                    validEndDate,
                                    updatedAt,
                                    operatorId
                                },
                                transaction: _session.Transaction,
                                cancellationToken: ct));
                        if (expired != 1)
                        {
                            throw new InvalidOperationException("過期排隊票券狀態更新失敗");
                        }

                        return await FindNextActivatablePassAsync(
                            ownerId,
                            today,
                            todayDate,
                            next.pass_sn,
                            updatedAt,
                            operatorId,
                            includeSingle,
                            ct, alreadyLocked);
                    }

                    return new QueuedPassActivation
                    {
                        PassSn = next.pass_sn,
                        ValidStartDate = validStartDate,
                        ValidEndDate = validEndDate
                    };
                }

                return null;
            }
        }

        private async Task ActivatePassAsync(
            QueuedPassActivation next,
            DateTime updatedAt,
            string operatorId,
            CancellationToken ct)
        {
            const string activateSql = """
                UPDATE dbo.sdt_ticket_pass
                SET valid_status = 'Active',
                    valid_sdate = @validStartDate,
                    valid_edate = @validEndDate,
                    update_dt = @updatedAt,
                    update_pn = @operatorId
                WHERE pass_sn = @passSn
                    AND valid_status = 'UnActive';
                """;

            var affected = await _session.Connection.ExecuteAsync(
                new CommandDefinition(
                    activateSql,
                    new
                    {
                        passSn = next.PassSn,
                        next.ValidStartDate,
                        next.ValidEndDate,
                        updatedAt,
                        operatorId
                    },
                    transaction: _session.Transaction,
                    cancellationToken: ct));
            if (affected != 1)
            {
                throw new InvalidOperationException("FIFO 票券啟用失敗");
            }
        }

        private static bool IsSingle(string ticketPlanKindCode) =>
            ticketPlanKindCode.Equals("SINGLE", StringComparison.OrdinalIgnoreCase);

        private async Task<TicketPassInsertRow> InsertAsync(
            TicketPass pass,
            int orderSn,
            int orderItemSn,
            CancellationToken ct)
        {
            const string sql = """
                INSERT INTO dbo.sdt_ticket_pass
                (
                    create_dt,
                    order_items_sn,
                    orders_sn,
                    owner_id,
                    ticket_plan_kind_code,
                    ticket_plan_kind_type,
                    renewed_from_pass_sn,
                    valid_status,
                    valid_sdate,
                    valid_edate,
                    ended_at,
                    end_reason,
                    credits_total,
                    credits_remaining,
                    create_pn
                )
                OUTPUT INSERTED.pass_sn, INSERTED.pass_id
                VALUES
                (
                    @CreateAt,
                    @OrderItemSn,
                    @OrderSn,
                    @OwnerId,
                    @TicketPlanKindCode,
                    @TicketPlanKindType,
                    @RenewedFromPassSn,
                    @ValidStatus,
                    @ValidStartDate,
                    @ValidEndDate,
                    @EndedAt,
                    @EndReason,
                    @CreditsTotal,
                    @CreditsRemaining,
                    @CreatePn
                );
                """;

            var isPack = pass.Plan.Type == TicketPlanType.Pack;
            try
            {
                return await _session.Connection.QuerySingleAsync<TicketPassInsertRow>(
                    new CommandDefinition(
                        sql,
                        new
                        {
                            CreateAt = pass.IssuedAt,
                            OrderItemSn = orderItemSn,
                            OrderSn = orderSn,
                            pass.OwnerId,
                            TicketPlanKindCode = pass.Plan.Id,
                            TicketPlanKindType = ToDatabaseType(pass.Plan.Type),
                            pass.RenewedFromPassSn,
                            ValidStatus = pass.ValidStatus.ToString(),
                            ValidStartDate = pass.ValidStartDate?.ToDateTime(TimeOnly.MinValue),
                            ValidEndDate = pass.ValidEndDate?.ToDateTime(TimeOnly.MinValue),
                            pass.EndedAt,
                            EndReason = pass.EndReason?.ToString(),
                            CreditsTotal = isPack ? pass.CreditsTotal : (int?)null,
                            CreditsRemaining = isPack ? pass.CreditsRemaining : (int?)null,
                            CreatePn = "ADMIN_PLACEHOLDER"
                        },
                        transaction: _session.Transaction,
                        cancellationToken: ct));
            }
            catch (SqlException ex) when (
                pass.RenewedFromPassSn is not null
                && ex.Number is 2601 or 2627)
            {
                throw new RenewalSourceAlreadyUsedException();
            }
        }

        private static string ToDatabaseType(TicketPlanType type) =>
            type == TicketPlanType.Pack ? "PACK" : "M_PASS";

        private sealed class TicketPassInsertRow
        {
            public int pass_sn { get; init; }
            public string pass_id { get; init; } = string.Empty;
        }

        private sealed class RenewalSourcePassRow
        {
            public int pass_sn { get; init; }
            public string? ticket_plan_family_code { get; init; }
            public string valid_status { get; init; } = string.Empty;
            public DateTime? valid_sdate { get; init; }
            public DateTime? valid_edate { get; init; }
            public DateTime? ended_at { get; init; }
            public string? end_reason { get; init; }
            public bool has_non_cancelled_renewal { get; init; }
            public bool has_cancelled_renewal { get; init; }
            public DateTime? last_cancelled_renewal_at { get; init; }
        }

        private sealed class CancellablePassRow
        {
            public int pass_sn { get; init; }
            public string pass_id { get; init; } = string.Empty;
            public string owner_id { get; init; } = string.Empty;
            public int? renewed_from_pass_sn { get; init; }
            public string ticket_plan_kind_type { get; init; } = string.Empty;
            public string valid_status { get; init; } = string.Empty;
            public int? credits_total { get; init; }
            public int? credits_remaining { get; init; }
        }

        internal sealed class QueuedPassRow
        {
            public int pass_sn { get; init; }
            public string ticket_plan_kind_code { get; init; } = string.Empty;
            public string? ticket_plan_family_code { get; init; }
            public int? renewed_from_pass_sn { get; init; }
            public int? ticket_plan_kind_default_expire_days { get; init; }
            public DateTime orders_create_dt { get; init; }
            public string? source_valid_status { get; init; }
            public DateTime? source_valid_edate { get; init; }
            public DateTime? source_ended_at { get; init; }
            public string? source_end_reason { get; init; }

            public DateOnly ActivationDate(DateOnly today, int? pendingDepletion = null)
            {
                if (renewed_from_pass_sn is null || renewed_from_pass_sn == pendingDepletion)
                    return today;

                var depleted = string.Equals(source_end_reason, "Depleted", StringComparison.OrdinalIgnoreCase);
                var ended = (depleted ? source_ended_at : source_valid_edate)
                    ?? throw new InvalidOperationException("續約票缺少來源結束日");
                return TicketActivationSchedule.GetRenewalStartDate(DateOnly.FromDateTime(ended),
                    DateOnly.FromDateTime(orders_create_dt), depleted ? TicketEndReason.Depleted : TicketEndReason.Expire);
            }

            public bool CanFollow(DateOnly today, int pendingDepletion)
            {
                var start = ActivationDate(today, pendingDepletion);
                return start <= today && (IsSingle(ticket_plan_kind_code)
                    || (ticket_plan_kind_default_expire_days is int days && days > 0
                        && TicketActivationSchedule.GetEndDate(start, days) >= today));
            }
        }

        private sealed class ActiveLifecycleRow
        {
            public int pass_sn { get; init; }
            public string pass_id { get; init; } = string.Empty;
            public string ticket_plan_kind_code { get; init; } = string.Empty;
            public string? ticket_plan_family_code { get; init; }
            public string ticket_plan_kind_type { get; init; } = string.Empty;
            public string valid_status { get; init; } = string.Empty;
            public DateTime? valid_edate { get; init; }
            public int? credits_remaining { get; init; }
            public DateTime? ended_at { get; init; }
            public string? end_reason { get; init; }
        }

        private sealed class QueuedPassActivation
        {
            public int PassSn { get; init; }
            public DateTime? ValidStartDate { get; init; }
            public DateTime? ValidEndDate { get; init; }
        }

        private sealed class ActivePassRow
        {
            public string order_items_payment_state { get; init; } = string.Empty;
            public string pass_id { get; init; } = string.Empty;
            public string ticket_plan_kind_code { get; init; } = string.Empty;
            public string ticket_plan_kind_type { get; init; } = string.Empty;
            public string valid_status { get; init; } = string.Empty;
            public DateTime? valid_sdate { get; init; }
            public DateTime? valid_edate { get; init; }
            public int? credits_remaining { get; init; }
        }
    }
}
