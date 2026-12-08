using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using DurableStack.Core.Abstractions;
using DurableStack.Core.Models;
using DurableStack.Core.Options;
using Microsoft.Data.SqlClient;

namespace DurableStack.SqlServer.Storage;

/// <summary>
/// SQL Server-backed job store. Due runs are claimed with UPDLOCK/READPAST/ROWLOCK
/// hints, so concurrent workers skip rather than block on rows another worker is
/// claiming, and leases are evaluated against the database clock (SYSUTCDATETIME()).
/// Lease durations are rounded up to whole seconds, and datetime parameters are sent
/// explicitly as datetime2. Tables live in the dbo schema. Completion writes are
/// lease-fenced, and a run whose lease expired with no attempts remaining is failed
/// terminally at claim time rather than reclaimed.
/// </summary>
public sealed class SqlServerJobStore : IDurableJobStore
{
    private const string ExhaustedLeaseErrorMessage =
        "Lease expired with no attempts remaining; the worker likely crashed during execution.";

    private readonly string _connectionString;
    private readonly string _jobsTableName;
    private readonly string _runsTableName;
    private readonly string _locksTableName;
    private readonly string _runtimeCommandReceiptsTableName;
    private readonly string _jobsTable;
    private readonly string _runsTable;
    private readonly string _locksTable;
    private readonly string _migrationsTable;
    private readonly string _runtimeCommandReceiptsTable;

    // v1: initial schema. v2: drop the never-used job_locks table (sp_getapplock is
    // used instead). v3: add runtime command receipts table. v4: add uploaded marker
    // and recorded timestamp for receipt upload dedupe.
    private const int CurrentSchemaVersion = 5;

    /// <summary>
    /// Initializes the store from the configured options. Requires a SQL Server connection
    /// string; table names are resolved from the configured table prefix and qualified
    /// with the dbo schema.
    /// </summary>
    public SqlServerJobStore(DurableStackOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var connectionString = options.SqlServer.ConnectionString;
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("SQL Server connection string is required.", nameof(connectionString));
        }

        _connectionString = connectionString;
        _jobsTableName = SqlServerTableNameResolver.Jobs(options);
        _runsTableName = SqlServerTableNameResolver.Runs(options);
        _locksTableName = SqlServerTableNameResolver.Locks(options);
        _runtimeCommandReceiptsTableName = SqlServerTableNameResolver.RuntimeCommandReceipts(options);
        _jobsTable = Qualify(_jobsTableName);
        _runsTable = Qualify(_runsTableName);
        _locksTable = Qualify(_locksTableName);
        _migrationsTable = Qualify(SqlServerTableNameResolver.Migrations(options));
        _runtimeCommandReceiptsTable = Qualify(_runtimeCommandReceiptsTableName);
    }

    /// <inheritdoc />
    public async Task<Guid> EnqueueAsync(
        string jobName,
        string jobType,
        string? payloadJson,
        DateTimeOffset scheduledForUtc,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        var runId = Guid.NewGuid();

        var sql = $"""
            insert into {_runsTable} (
                id,
                job_name,
                job_type,
                status,
                payload_json,
                scheduled_for_utc,
                schedule_slot_utc,
                attempt,
                max_attempts,
                created_at_utc,
                updated_at_utc)
            values (
                @id,
                @job_name,
                @job_type,
                N'pending',
                @payload_json,
                @scheduled_for_utc,
                null,
                0,
                @max_attempts,
                SYSUTCDATETIME(),
                SYSUTCDATETIME());
            """;

        await ExecuteNonQueryAsync(
            sql,
            cancellationToken,
            new SqlParameter("@id", runId),
            new SqlParameter("@job_name", jobName),
            new SqlParameter("@job_type", jobType),
            new SqlParameter("@payload_json", (object?)payloadJson ?? DBNull.Value),
            UtcDateTime2Parameter("@scheduled_for_utc", scheduledForUtc.UtcDateTime),
            new SqlParameter("@max_attempts", maxAttempts));

        return runId;
    }

    /// <inheritdoc />
    public async Task<Guid?> TryEnqueueIfNoActiveRunAsync(
        string jobName,
        string jobType,
        string? payloadJson,
        DateTimeOffset scheduledForUtc,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        var runId = Guid.NewGuid();

        var sql = $"""
            insert into {_runsTable} (
                id,
                job_name,
                job_type,
                status,
                payload_json,
                scheduled_for_utc,
                schedule_slot_utc,
                attempt,
                max_attempts,
                created_at_utc,
                updated_at_utc)
            select
                @id,
                @job_name,
                @job_type,
                N'pending',
                @payload_json,
                @scheduled_for_utc,
                null,
                0,
                @max_attempts,
                SYSUTCDATETIME(),
                SYSUTCDATETIME()
            where not exists (
                select 1
                from {_runsTable}
                where job_name = @job_name
                  and status in (N'pending', N'leased'));
            """;

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange(
        [
            new SqlParameter("@id", runId),
            new SqlParameter("@job_name", jobName),
            new SqlParameter("@job_type", jobType),
            new SqlParameter("@payload_json", (object?)payloadJson ?? DBNull.Value),
            UtcDateTime2Parameter("@scheduled_for_utc", scheduledForUtc.UtcDateTime),
            new SqlParameter("@max_attempts", maxAttempts),
        ]);

        var affected = await command.ExecuteNonQueryAsync(cancellationToken);

        return affected > 0 ? runId : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<JobRunRecord>> ClaimDueRunsAsync(
        string workerName,
        int batchSize,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        using var suppressed = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);

        var leaseSeconds = Math.Max(1, (int)Math.Ceiling(leaseDuration.TotalSeconds));

        // Quarantine poison runs: a run whose lease expired with no attempts left
        // (worker crashed mid-execution) is failed terminally instead of being
        // reclaimed and crash-looping forever.
        var reapSql = $"""
            update {_runsTable} with (rowlock, readpast)
            set
                status = N'failed',
                completed_at_utc = SYSUTCDATETIME(),
                lease_owner = null,
                lease_token = null,
                lease_until_utc = null,
                error_message = @error_message,
                error_detail = null,
                updated_at_utc = SYSUTCDATETIME()
            where status = N'leased'
              and lease_until_utc is not null
              and lease_until_utc <= SYSUTCDATETIME()
              and attempt >= max_attempts;
            """;

        var sql = $"""
            ;with due_runs as (
                select top (@batch_size) id
                from {_runsTable} with (updlock, readpast, rowlock)
                where attempt < max_attempts
                  and ((
                    status = N'pending'
                    and scheduled_for_utc <= SYSUTCDATETIME())
                   or (
                    status = N'leased'
                    and lease_until_utc is not null
                    and lease_until_utc <= SYSUTCDATETIME()))
                order by scheduled_for_utc asc
            )
            update r
            set
                status = N'leased',
                lease_owner = @worker_name,
                -- A fresh token on every claim (NEWID() is evaluated per row), including a
                -- reclaim by the same worker, and a strictly increasing fencing token.
                lease_token = NEWID(),
                fencing_token = r.fencing_token + 1,
                lease_until_utc = DATEADD(second, @lease_seconds, SYSUTCDATETIME()),
                started_at_utc = ISNULL(r.started_at_utc, SYSUTCDATETIME()),
                attempt = r.attempt + 1,
                updated_at_utc = SYSUTCDATETIME()
            output
                inserted.id,
                inserted.job_name,
                inserted.job_type,
                inserted.status,
                inserted.payload_json,
                inserted.scheduled_for_utc,
                inserted.started_at_utc,
                inserted.completed_at_utc,
                inserted.attempt,
                inserted.max_attempts,
                inserted.lease_owner,
                inserted.lease_until_utc,
                inserted.lease_token,
                inserted.fencing_token,
                inserted.error_message,
                deleted.status as previous_status
            from {_runsTable} as r
            inner join due_runs on due_runs.id = r.id;
            """;

        var runs = new List<JobRunRecord>();

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using (var reapCommand = new SqlCommand(reapSql, connection))
        {
            reapCommand.Parameters.AddWithValue("@error_message", ExhaustedLeaseErrorMessage);
            await reapCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange(
        [
            new SqlParameter("@batch_size", batchSize),
            new SqlParameter("@worker_name", workerName),
            new SqlParameter("@lease_seconds", leaseSeconds),
        ]);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            runs.Add(MapRun(reader));
        }

        suppressed.Complete();

        return runs;
    }

    /// <inheritdoc />
    public async Task<bool> MarkSucceededAsync(Guid runId, string workerName, CancellationToken cancellationToken)
    {
        // Fenced write: only the current lease owner may record the outcome, so a
        // worker whose lease was reclaimed cannot overwrite the new owner's state.
        var sql = $"""
            update {_runsTable}
            set
                status = N'succeeded',
                completed_at_utc = SYSUTCDATETIME(),
                lease_owner = null,
                lease_token = null,
                lease_until_utc = null,
                error_message = null,
                error_detail = null,
                updated_at_utc = SYSUTCDATETIME()
            where id = @id
              and status = N'leased'
              and lease_owner = @worker_name;
            """;

        var affected = await ExecuteNonQueryAsync(
            sql,
            cancellationToken,
            new SqlParameter("@id", runId),
            new SqlParameter("@worker_name", workerName));
        return affected > 0;
    }

    /// <inheritdoc />
    public async Task<bool> MarkSucceededAsync(Guid runId, Guid leaseToken, CancellationToken cancellationToken)
    {
        // Fenced write: only the current lease owner may record the outcome, so a
        // worker whose lease was reclaimed cannot overwrite the new owner's state.
        var sql = $"""
            update {_runsTable}
            set
                status = N'succeeded',
                completed_at_utc = SYSUTCDATETIME(),
                lease_owner = null,
                lease_token = null,
                lease_until_utc = null,
                error_message = null,
                error_detail = null,
                updated_at_utc = SYSUTCDATETIME()
            where id = @id
              and status = N'leased'
              and lease_token = @lease_token;
            """;

        var affected = await ExecuteNonQueryAsync(
            sql,
            cancellationToken,
            new SqlParameter("@id", runId),
            new SqlParameter("@lease_token", leaseToken));
        return affected > 0;
    }

    /// <inheritdoc />
    public async Task<bool> CancelRunAsync(Guid runId, CancellationToken cancellationToken)
    {
        var sql = $"""
            update {_runsTable}
            set
                status = N'failed',
                completed_at_utc = SYSUTCDATETIME(),
                lease_owner = null,
                lease_token = null,
                lease_until_utc = null,
                error_message = @error_message,
                updated_at_utc = SYSUTCDATETIME()
            where id = @id
              and status in (N'pending', N'leased');
            """;

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@id", runId);
        command.Parameters.AddWithValue("@error_message", "Run was cancelled.");

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <inheritdoc />
    public async Task<bool> MarkFailedAsync(
        Guid runId,
        string workerName,
        Exception exception,
        bool retry,
        DateTimeOffset? retryAtUtc,
        CancellationToken cancellationToken)
    {
        string sql;
        List<SqlParameter> parameters;

        if (retry && retryAtUtc.HasValue)
        {
            sql = $"""
                update {_runsTable}
                set
                    status = N'pending',
                    scheduled_for_utc = @retry_at_utc,
                    lease_owner = null,
                    lease_token = null,
                    lease_until_utc = null,
                    error_message = @error_message,
                    error_detail = @error_detail,
                    completed_at_utc = null,
                    updated_at_utc = SYSUTCDATETIME()
                where id = @id
                  and status = N'leased'
                  and lease_owner = @worker_name;
                """;

            parameters =
            [
                new SqlParameter("@id", runId),
                new SqlParameter("@worker_name", workerName),
                UtcDateTime2Parameter("@retry_at_utc", retryAtUtc.Value.UtcDateTime),
                new SqlParameter("@error_message", exception.Message),
                new SqlParameter("@error_detail", exception.ToString()),
            ];
        }
        else
        {
            sql = $"""
                update {_runsTable}
                set
                    status = N'failed',
                    completed_at_utc = SYSUTCDATETIME(),
                    lease_owner = null,
                    lease_token = null,
                    lease_until_utc = null,
                    error_message = @error_message,
                    error_detail = @error_detail,
                    updated_at_utc = SYSUTCDATETIME()
                where id = @id
                  and status = N'leased'
                  and lease_owner = @worker_name;
                """;

            parameters =
            [
                new SqlParameter("@id", runId),
                new SqlParameter("@worker_name", workerName),
                new SqlParameter("@error_message", exception.Message),
                new SqlParameter("@error_detail", exception.ToString()),
            ];
        }

        var affected = await ExecuteNonQueryAsync(sql, cancellationToken, parameters.ToArray());
        return affected > 0;
    }

    /// <inheritdoc />
    public async Task<bool> MarkFailedAsync(
        Guid runId,
        Guid leaseToken,
        Exception exception,
        bool retry,
        DateTimeOffset? retryAtUtc,
        CancellationToken cancellationToken)
    {
        string sql;
        List<SqlParameter> parameters;

        if (retry && retryAtUtc.HasValue)
        {
            sql = $"""
                update {_runsTable}
                set
                    status = N'pending',
                    scheduled_for_utc = @retry_at_utc,
                    lease_owner = null,
                    lease_token = null,
                    lease_until_utc = null,
                    error_message = @error_message,
                    error_detail = @error_detail,
                    completed_at_utc = null,
                    updated_at_utc = SYSUTCDATETIME()
                where id = @id
                  and status = N'leased'
                  and lease_token = @lease_token;
                """;

            parameters =
            [
                new SqlParameter("@id", runId),
                new SqlParameter("@lease_token", leaseToken),
                UtcDateTime2Parameter("@retry_at_utc", retryAtUtc.Value.UtcDateTime),
                new SqlParameter("@error_message", exception.Message),
                new SqlParameter("@error_detail", exception.ToString()),
            ];
        }
        else
        {
            sql = $"""
                update {_runsTable}
                set
                    status = N'failed',
                    completed_at_utc = SYSUTCDATETIME(),
                    lease_owner = null,
                    lease_token = null,
                    lease_until_utc = null,
                    error_message = @error_message,
                    error_detail = @error_detail,
                    updated_at_utc = SYSUTCDATETIME()
                where id = @id
                  and status = N'leased'
                  and lease_token = @lease_token;
                """;

            parameters =
            [
                new SqlParameter("@id", runId),
                new SqlParameter("@lease_token", leaseToken),
                new SqlParameter("@error_message", exception.Message),
                new SqlParameter("@error_detail", exception.ToString()),
            ];
        }

        var affected = await ExecuteNonQueryAsync(sql, cancellationToken, parameters.ToArray());
        return affected > 0;
    }

    /// <inheritdoc />
    public async Task<JobRunRecord?> GetRunAsync(Guid runId, CancellationToken cancellationToken)
    {
        var sql = $"""
            select
                id,
                job_name,
                job_type,
                status,
                payload_json,
                scheduled_for_utc,
                schedule_slot_utc,
                started_at_utc,
                completed_at_utc,
                attempt,
                max_attempts,
                lease_owner,
                lease_until_utc,
                lease_token,
                fencing_token,
                error_message
            from {_runsTable}
            where id = @id;
            """;

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@id", runId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            return MapRun(reader);
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<JobRunRecord>> GetRunsAsync(CancellationToken cancellationToken)
    {
        var sql = $"""
            select
                id,
                job_name,
                job_type,
                status,
                payload_json,
                scheduled_for_utc,
                schedule_slot_utc,
                started_at_utc,
                completed_at_utc,
                attempt,
                max_attempts,
                lease_owner,
                lease_until_utc,
                lease_token,
                fencing_token,
                error_message
            from {_runsTable}
            order by scheduled_for_utc desc;
            """;

        var runs = new List<JobRunRecord>();

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var command = new SqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            runs.Add(MapRun(reader));
        }

        return runs;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<JobRunRecord>> GetRunsByJobNameAsync(
        string jobName,
        int take,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            select top (@take)
                id,
                job_name,
                job_type,
                status,
                payload_json,
                scheduled_for_utc,
                schedule_slot_utc,
                started_at_utc,
                completed_at_utc,
                attempt,
                max_attempts,
                lease_owner,
                lease_until_utc,
                lease_token,
                fencing_token,
                error_message
            from {_runsTable}
            where job_name = @job_name
            order by scheduled_for_utc desc;
            """;

        var runs = new List<JobRunRecord>();

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@take", Math.Max(1, take));
        command.Parameters.AddWithValue("@job_name", jobName);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            runs.Add(MapRun(reader));
        }

        return runs;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<JobRunRecord>> GetRecentRunsAsync(
        int take,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            select top (@take)
                id,
                job_name,
                job_type,
                status,
                payload_json,
                scheduled_for_utc,
                schedule_slot_utc,
                started_at_utc,
                completed_at_utc,
                attempt,
                max_attempts,
                lease_owner,
                lease_until_utc,
                lease_token,
                fencing_token,
                error_message
            from {_runsTable}
            order by scheduled_for_utc desc;
            """;

        var runs = new List<JobRunRecord>();

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@take", Math.Max(1, take));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            runs.Add(MapRun(reader));
        }

        return runs;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<JobRunRecord>> GetRunsByStatusAsync(
        string status,
        int take,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            select top (@take)
                id,
                job_name,
                job_type,
                status,
                payload_json,
                scheduled_for_utc,
                schedule_slot_utc,
                started_at_utc,
                completed_at_utc,
                attempt,
                max_attempts,
                lease_owner,
                lease_until_utc,
                lease_token,
                fencing_token,
                error_message
            from {_runsTable}
            where status = @status
            order by scheduled_for_utc desc;
            """;

        var runs = new List<JobRunRecord>();

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@take", Math.Max(1, take));
        command.Parameters.AddWithValue("@status", status);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            runs.Add(MapRun(reader));
        }

        return runs;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<JobRunRecord>> GetEnqueuedRunsAsync(
        int take,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            select top (@take)
                id,
                job_name,
                job_type,
                status,
                payload_json,
                scheduled_for_utc,
                schedule_slot_utc,
                started_at_utc,
                completed_at_utc,
                attempt,
                max_attempts,
                lease_owner,
                lease_until_utc,
                lease_token,
                fencing_token,
                error_message
            from {_runsTable}
            where schedule_slot_utc is null
            order by scheduled_for_utc desc;
            """;

        var runs = new List<JobRunRecord>();

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@take", Math.Max(1, take));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            runs.Add(MapRun(reader));
        }

        return runs;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RecurringJobState>> GetRecurringJobsAsync(
        bool includeDisabled,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            select
                name,
                job_type,
                cron_expression,
                time_zone,
                max_attempts,
                retry_behavior,
                retry_initial_delay_seconds,
                enabled,
                allow_concurrent_runs,
                next_run_at_utc
            from {_jobsTable}
            where schedule_type = N'cron'
              and cron_expression is not null
              and (@include_disabled = 1 or enabled = 1)
            order by name asc;
            """;

        var jobs = new List<RecurringJobState>();

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@include_disabled", includeDisabled);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            jobs.Add(new RecurringJobState
            {
                JobName = reader.GetString(reader.GetOrdinal("name")),
                JobType = reader.GetString(reader.GetOrdinal("job_type")),
                CronExpression = reader.GetString(reader.GetOrdinal("cron_expression")),
                TimeZone = reader.GetString(reader.GetOrdinal("time_zone")),
                MaxAttempts = reader.GetInt32(reader.GetOrdinal("max_attempts")),
                RetryBehavior = ParseRetryBehavior(reader, "retry_behavior"),
                RetryInitialDelaySeconds = AsOptionalInt32(reader, "retry_initial_delay_seconds"),
                Enabled = reader.GetBoolean(reader.GetOrdinal("enabled")),
                AllowConcurrentRuns = reader.GetBoolean(reader.GetOrdinal("allow_concurrent_runs")),
                NextRunAtUtc = AsOptionalUtcDateTimeOffset(reader, "next_run_at_utc") ?? DateTimeOffset.MinValue,
            });
        }

        return jobs;
    }

    /// <inheritdoc />
    public async Task<bool> SetRecurringJobEnabledAsync(
        string jobName,
        bool enabled,
        DateTimeOffset? nextRunAtUtc,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            update {_jobsTable}
            set
                enabled = @enabled,
                next_run_at_utc = @next_run_at_utc,
                updated_at_utc = SYSUTCDATETIME()
            where name = @name
              and schedule_type = N'cron';
            """;

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@enabled", enabled);
        command.Parameters.Add(UtcDateTime2Parameter("@next_run_at_utc", nextRunAtUtc?.UtcDateTime));
        command.Parameters.AddWithValue("@name", jobName);

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <inheritdoc />
    public async Task<bool> UpdateRecurringJobScheduleAsync(
        string jobName,
        string cronExpression,
        string timeZone,
        DateTimeOffset nextRunAtUtc,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            update {_jobsTable}
            set
                cron_expression = @cron_expression,
                time_zone = @time_zone,
                next_run_at_utc = @next_run_at_utc,
                updated_at_utc = SYSUTCDATETIME()
            where name = @name
              and schedule_type = N'cron';
            """;

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@cron_expression", cronExpression);
        command.Parameters.AddWithValue("@time_zone", timeZone);
        command.Parameters.Add(UtcDateTime2Parameter("@next_run_at_utc", nextRunAtUtc.UtcDateTime));
        command.Parameters.AddWithValue("@name", jobName);

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <inheritdoc />
    public async Task<int> PruneHistoricalRunsAsync(
        DateTimeOffset completedBeforeUtc,
        int batchSize,
        CancellationToken cancellationToken)
    {
        using var suppressed = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);

        var sql = $"""
            ;with to_delete as (
                select top (@batch_size) id
                from {_runsTable} with (READPAST)
                where status in (N'succeeded', N'failed')
                  and completed_at_utc is not null
                  and completed_at_utc < @completed_before_utc
                order by completed_at_utc asc
            )
            delete r
            from {_runsTable} as r
            inner join to_delete on r.id = to_delete.id;
            """;

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@batch_size", Math.Max(1, batchSize));
        command.Parameters.Add(UtcDateTime2Parameter("@completed_before_utc", completedBeforeUtc.UtcDateTime));

        var deleted = await command.ExecuteNonQueryAsync(cancellationToken);
        suppressed.Complete();

        return deleted;
    }

    /// <inheritdoc />
    public async Task UpsertRecurringJobAsync(
        DurableJobRegistration registration,
        DateTimeOffset nextRunAtUtc,
        CancellationToken cancellationToken)
    {
        if (!registration.IsRecurring || string.IsNullOrWhiteSpace(registration.CronExpression))
        {
            return;
        }

        var sql = $"""
            update {_jobsTable}
            set
                job_type = @job_type,
                schedule_type = N'cron',
                cron_expression = @cron_expression,
                time_zone = @time_zone,
                enabled = @enabled,
                allow_concurrent_runs = @allow_concurrent_runs,
                retry_behavior = @retry_behavior,
                retry_initial_delay_seconds = @retry_initial_delay_seconds,
                max_attempts = @max_attempts,
                next_run_at_utc = @next_run_at_utc,
                updated_at_utc = SYSUTCDATETIME()
            where name = @name;

            if @@ROWCOUNT = 0
            begin
                insert into {_jobsTable} (
                    id,
                    name,
                    job_type,
                    schedule_type,
                    cron_expression,
                    time_zone,
                    enabled,
                    allow_concurrent_runs,
                    retry_behavior,
                    retry_initial_delay_seconds,
                    max_attempts,
                    next_run_at_utc,
                    created_at_utc,
                    updated_at_utc)
                values (
                    @id,
                    @name,
                    @job_type,
                    N'cron',
                    @cron_expression,
                    @time_zone,
                    @enabled,
                    @allow_concurrent_runs,
                    @retry_behavior,
                    @retry_initial_delay_seconds,
                    @max_attempts,
                    @next_run_at_utc,
                    SYSUTCDATETIME(),
                    SYSUTCDATETIME());
            end
            """;

        await ExecuteNonQueryAsync(
            sql,
            cancellationToken,
            new SqlParameter("@id", Guid.NewGuid()),
            new SqlParameter("@name", registration.JobName),
            new SqlParameter("@job_type", registration.JobType.AssemblyQualifiedName ?? registration.JobType.FullName ?? registration.JobType.Name),
            new SqlParameter("@cron_expression", registration.CronExpression),
            new SqlParameter("@time_zone", registration.TimeZone),
            new SqlParameter("@enabled", registration.Enabled),
            new SqlParameter("@allow_concurrent_runs", registration.AllowConcurrentRuns),
            new SqlParameter("@retry_behavior", (object?)ToRetryBehaviorValue(registration.RetryBehavior) ?? DBNull.Value),
            new SqlParameter("@retry_initial_delay_seconds", (object?)registration.RetryInitialDelaySeconds ?? DBNull.Value),
            new SqlParameter("@max_attempts", registration.MaxAttempts),
            UtcDateTime2Parameter("@next_run_at_utc", nextRunAtUtc.UtcDateTime));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RecurringJobState>> GetDueRecurringJobsAsync(
        DateTimeOffset nowUtc,
        int batchSize,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            select top (@batch_size)
                name,
                job_type,
                cron_expression,
                time_zone,
                max_attempts,
                retry_behavior,
                retry_initial_delay_seconds,
                enabled,
                allow_concurrent_runs,
                next_run_at_utc
            from {_jobsTable}
            where enabled = 1
              and schedule_type = N'cron'
              and next_run_at_utc is not null
              and next_run_at_utc <= @now_utc
            order by next_run_at_utc asc;
            """;

        var jobs = new List<RecurringJobState>();

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add(UtcDateTime2Parameter("@now_utc", nowUtc.UtcDateTime));
        command.Parameters.AddWithValue("@batch_size", batchSize);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            jobs.Add(new RecurringJobState
            {
                JobName = reader.GetString(reader.GetOrdinal("name")),
                JobType = reader.GetString(reader.GetOrdinal("job_type")),
                CronExpression = reader.GetString(reader.GetOrdinal("cron_expression")),
                TimeZone = reader.GetString(reader.GetOrdinal("time_zone")),
                MaxAttempts = reader.GetInt32(reader.GetOrdinal("max_attempts")),
                RetryBehavior = ParseRetryBehavior(reader, "retry_behavior"),
                RetryInitialDelaySeconds = AsOptionalInt32(reader, "retry_initial_delay_seconds"),
                Enabled = reader.GetBoolean(reader.GetOrdinal("enabled")),
                AllowConcurrentRuns = reader.GetBoolean(reader.GetOrdinal("allow_concurrent_runs")),
                NextRunAtUtc = AsUtcDateTimeOffset(reader, "next_run_at_utc"),
            });
        }

        return jobs;
    }

    /// <inheritdoc />
    public async Task UpdateRecurringNextRunAsync(
        string jobName,
        DateTimeOffset nextRunAtUtc,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            update {_jobsTable}
            set
                next_run_at_utc = @next_run_at_utc,
                updated_at_utc = SYSUTCDATETIME()
            where name = @name;
            """;

        await ExecuteNonQueryAsync(
            sql,
            cancellationToken,
            UtcDateTime2Parameter("@next_run_at_utc", nextRunAtUtc.UtcDateTime),
            new SqlParameter("@name", jobName));
    }

    /// <inheritdoc />
    public async Task<bool> TryMaterializeRecurringRunAsync(
        RecurringJobState recurring,
        DurableJobRegistration registration,
        DateTimeOffset nextRunAtUtc,
        CancellationToken cancellationToken)
    {
        var runId = Guid.NewGuid();
        var jobType = registration.JobType.AssemblyQualifiedName ?? registration.JobType.FullName ?? registration.JobType.Name;

        var sql = $"""
            declare @claimed table (name nvarchar(256) not null);

            update {_jobsTable}
            set
                next_run_at_utc = @next_run_at_utc,
                last_run_at_utc = @scheduled_for_utc,
                updated_at_utc = SYSUTCDATETIME()
            output inserted.name into @claimed(name)
            where name = @name
              and enabled = 1
              and schedule_type = N'cron'
              and next_run_at_utc = @expected_next_run_at_utc
              and (
                  (
                      allow_concurrent_runs = 0
                      and not exists (
                          select 1
                          from {_runsTable} active
                          where active.job_name = @name
                            and active.status in (N'pending', N'leased'))
                  )
                  or (
                      allow_concurrent_runs = 1
                      and not exists (
                          select 1
                          from {_runsTable} active
                          where active.job_name = @name
                            and active.status = N'pending')
                  ));
            
            insert into {_runsTable} (
                id,
                job_name,
                job_type,
                status,
                payload_json,
                scheduled_for_utc,
                schedule_slot_utc,
                attempt,
                max_attempts,
                created_at_utc,
                updated_at_utc)
            select
                @run_id,
                @job_name,
                @job_type,
                N'pending',
                null,
                @scheduled_for_utc,
                @scheduled_for_utc,
                0,
                @max_attempts,
                SYSUTCDATETIME(),
                SYSUTCDATETIME()
            from @claimed;
            """;

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange(
        [
            UtcDateTime2Parameter("@next_run_at_utc", nextRunAtUtc.UtcDateTime),
            UtcDateTime2Parameter("@scheduled_for_utc", recurring.NextRunAtUtc.UtcDateTime),
            UtcDateTime2Parameter("@expected_next_run_at_utc", recurring.NextRunAtUtc.UtcDateTime),
            new SqlParameter("@name", recurring.JobName),
            new SqlParameter("@run_id", runId),
            new SqlParameter("@job_name", registration.JobName),
            new SqlParameter("@job_type", jobType),
            new SqlParameter("@max_attempts", registration.MaxAttempts),
        ]);

        try
        {
            var affected = await command.ExecuteNonQueryAsync(cancellationToken);
            return affected > 0;
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<bool> ExtendLeaseAsync(
        Guid runId,
        string workerName,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        var leaseSeconds = Math.Max(1, (int)Math.Ceiling(leaseDuration.TotalSeconds));

        var sql = $"""
            update {_runsTable}
            set
                lease_until_utc = DATEADD(second, @lease_seconds, SYSUTCDATETIME()),
                updated_at_utc = SYSUTCDATETIME()
            where id = @id
              and status = N'leased'
              and lease_owner = @worker_name;
            """;

        var affected = await ExecuteNonQueryAsync(
            sql,
            cancellationToken,
            new SqlParameter("@id", runId),
            new SqlParameter("@worker_name", workerName),
            new SqlParameter("@lease_seconds", leaseSeconds));
        return affected > 0;
    }

    /// <inheritdoc />
    public async Task<bool> ExtendLeaseAsync(
        Guid runId,
        Guid leaseToken,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        var leaseSeconds = Math.Max(1, (int)Math.Ceiling(leaseDuration.TotalSeconds));

        var sql = $"""
            update {_runsTable}
            set
                lease_until_utc = DATEADD(second, @lease_seconds, SYSUTCDATETIME()),
                updated_at_utc = SYSUTCDATETIME()
            where id = @id
              and status = N'leased'
              and lease_token = @lease_token;
            """;

        var affected = await ExecuteNonQueryAsync(
            sql,
            cancellationToken,
            new SqlParameter("@id", runId),
            new SqlParameter("@lease_token", leaseToken),
            new SqlParameter("@lease_seconds", leaseSeconds));
        return affected > 0;
    }

    /// <inheritdoc />
    public async Task<bool> TryLeaseRuntimeCommandReceiptAsync(
        string commandId,
        string workerName,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        var leaseSeconds = Math.Max(1, (int)Math.Ceiling(leaseDuration.TotalSeconds));

        var sql = $"""
            declare @affected int = 0;

            update {_runtimeCommandReceiptsTable}
            set
                status = N'leased',
                lease_owner = @worker_name,
                lease_until_utc = dateadd(second, @lease_seconds, sysutcdatetime()),
                last_received_at_utc = sysutcdatetime(),
                recorded_at_utc = sysutcdatetime(),
                started_at_utc = null,
                completed_at_utc = null,
                run_id = null,
                error_code = null,
                error_message = null,
                uploaded_to_platform = 0,
                updated_at_utc = sysutcdatetime()
            where command_id = @command_id
              and status not in (N'succeeded', N'failed')
              and (
                lease_owner is null
                or lease_until_utc is null
                or lease_until_utc <= sysutcdatetime()
                or lease_owner = @worker_name);

            set @affected = @@rowcount;

            if @affected = 0
               and not exists (select 1 from {_runtimeCommandReceiptsTable} with (updlock, holdlock) where command_id = @command_id)
            begin
                insert into {_runtimeCommandReceiptsTable} (
                    command_id,
                    status,
                    lease_owner,
                    lease_until_utc,
                    first_received_at_utc,
                    last_received_at_utc,
                    recorded_at_utc,
                    created_at_utc,
                    updated_at_utc,
                    uploaded_to_platform)
                values (
                    @command_id,
                    N'leased',
                    @worker_name,
                    dateadd(second, @lease_seconds, sysutcdatetime()),
                    sysutcdatetime(),
                    sysutcdatetime(),
                    sysutcdatetime(),
                    sysutcdatetime(),
                    sysutcdatetime(),
                    0);

                set @affected = @@rowcount;
            end

            select @affected;
            """;

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange(
        [
            new SqlParameter("@command_id", commandId),
            new SqlParameter("@worker_name", workerName),
            new SqlParameter("@lease_seconds", leaseSeconds),
        ]);

        try
        {
            var result = await command.ExecuteScalarAsync(cancellationToken);
            var affected = Convert.ToInt32(result ?? 0, System.Globalization.CultureInfo.InvariantCulture);
            return affected > 0;
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<bool> MarkRuntimeCommandAcknowledgedAsync(
        string commandId,
        string workerName,
        DateTimeOffset recordedAtUtc,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            update {_runtimeCommandReceiptsTable}
            set
                status = N'acknowledged',
                last_received_at_utc = @recorded_at_utc,
                recorded_at_utc = @recorded_at_utc,
                started_at_utc = isnull(started_at_utc, @recorded_at_utc),
                completed_at_utc = null,
                run_id = null,
                error_code = null,
                error_message = null,
                uploaded_to_platform = 0,
                updated_at_utc = sysutcdatetime()
            where command_id = @command_id
              and lease_owner = @worker_name
              and status in (N'leased', N'acknowledged');
            """;

        var affected = await ExecuteNonQueryAsync(
            sql,
            cancellationToken,
            new SqlParameter("@command_id", commandId),
            new SqlParameter("@worker_name", workerName),
            UtcDateTime2Parameter("@recorded_at_utc", recordedAtUtc.UtcDateTime));
        return affected > 0;
    }

    /// <inheritdoc />
    public async Task<bool> MarkRuntimeCommandSucceededAsync(
        string commandId,
        string workerName,
        DateTimeOffset recordedAtUtc,
        DateTimeOffset completedAtUtc,
        Guid? runId,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            update {_runtimeCommandReceiptsTable}
            set
                status = N'succeeded',
                lease_owner = null,
                lease_until_utc = null,
                last_received_at_utc = @recorded_at_utc,
                recorded_at_utc = @recorded_at_utc,
                started_at_utc = isnull(started_at_utc, @recorded_at_utc),
                completed_at_utc = @completed_at_utc,
                run_id = @run_id,
                error_code = null,
                error_message = null,
                uploaded_to_platform = 0,
                updated_at_utc = sysutcdatetime()
            where command_id = @command_id
              and lease_owner = @worker_name
              and status in (N'leased', N'acknowledged');
            """;

        var affected = await ExecuteNonQueryAsync(
            sql,
            cancellationToken,
            new SqlParameter("@command_id", commandId),
            new SqlParameter("@worker_name", workerName),
            UtcDateTime2Parameter("@recorded_at_utc", recordedAtUtc.UtcDateTime),
            UtcDateTime2Parameter("@completed_at_utc", completedAtUtc.UtcDateTime),
            new SqlParameter("@run_id", (object?)runId ?? DBNull.Value));
        return affected > 0;
    }

    /// <inheritdoc />
    public async Task<bool> MarkRuntimeCommandFailedAsync(
        string commandId,
        string workerName,
        DateTimeOffset recordedAtUtc,
        DateTimeOffset completedAtUtc,
        string? errorCode,
        string? errorMessage,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            update {_runtimeCommandReceiptsTable}
            set
                status = N'failed',
                lease_owner = null,
                lease_until_utc = null,
                last_received_at_utc = @recorded_at_utc,
                recorded_at_utc = @recorded_at_utc,
                started_at_utc = isnull(started_at_utc, @recorded_at_utc),
                completed_at_utc = @completed_at_utc,
                run_id = null,
                error_code = @error_code,
                error_message = @error_message,
                uploaded_to_platform = 0,
                updated_at_utc = sysutcdatetime()
            where command_id = @command_id
              and lease_owner = @worker_name
              and status in (N'leased', N'acknowledged');
            """;

        var affected = await ExecuteNonQueryAsync(
            sql,
            cancellationToken,
            new SqlParameter("@command_id", commandId),
            new SqlParameter("@worker_name", workerName),
            UtcDateTime2Parameter("@recorded_at_utc", recordedAtUtc.UtcDateTime),
            UtcDateTime2Parameter("@completed_at_utc", completedAtUtc.UtcDateTime),
            new SqlParameter("@error_code", (object?)errorCode ?? DBNull.Value),
            new SqlParameter("@error_message", (object?)errorMessage ?? DBNull.Value));
        return affected > 0;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RuntimeCommandReceiptRecord>> GetRuntimeCommandReceiptsAsync(
        int take,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            select top (@take)
                command_id,
                status,
                error_code,
                error_message,
                run_id,
                recorded_at_utc,
                completed_at_utc
            from {_runtimeCommandReceiptsTable}
            where uploaded_to_platform = 0
              and status in (N'acknowledged', N'succeeded', N'failed')
            order by recorded_at_utc asc;
            """;

        var results = new List<RuntimeCommandReceiptRecord>();

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@take", Math.Max(1, take));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var runIdOrdinal = reader.GetOrdinal("run_id");
            var completedAtOrdinal = reader.GetOrdinal("completed_at_utc");

            results.Add(new RuntimeCommandReceiptRecord
            {
                CommandId = reader.GetString(reader.GetOrdinal("command_id")),
                Status = reader.GetString(reader.GetOrdinal("status")),
                ErrorCode = reader.IsDBNull(reader.GetOrdinal("error_code")) ? null : reader.GetString(reader.GetOrdinal("error_code")),
                ErrorMessage = reader.IsDBNull(reader.GetOrdinal("error_message")) ? null : reader.GetString(reader.GetOrdinal("error_message")),
                RunId = reader.IsDBNull(runIdOrdinal) ? null : reader.GetGuid(runIdOrdinal),
                RecordedAtUtc = AsUtcDateTimeOffset(reader, "recorded_at_utc"),
                CompletedAtUtc = reader.IsDBNull(completedAtOrdinal)
                    ? null
                    : AsUtcDateTimeOffset(reader, "completed_at_utc"),
            });
        }

        return results;
    }

    /// <inheritdoc />
    public async Task<bool> MarkRuntimeCommandReceiptUploadedAsync(
        string commandId,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            update {_runtimeCommandReceiptsTable}
            set
                uploaded_to_platform = 1,
                updated_at_utc = sysutcdatetime()
            where command_id = @command_id
              and uploaded_to_platform = 0;
            """;

        var affected = await ExecuteNonQueryAsync(
            sql,
            cancellationToken,
            new SqlParameter("@command_id", commandId));
        return affected > 0;
    }

    /// <summary>
    /// Creates or upgrades the schema to the current version, recording each applied
    /// version in the schema migrations table. Concurrent workers are serialized with
    /// sp_getapplock, and SQL Server's transactional DDL applies each migration atomically.
    /// Returns without locking when the schema is already current.
    /// </summary>
    public async Task EnsureMigrationsAppliedAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await EnsureSchemaVersionTableAsync(connection, cancellationToken);
        if (await GetSchemaVersionAsync(connection, null, cancellationToken) >= CurrentSchemaVersion)
        {
            return;
        }

        // sp_getapplock serializes concurrent workers booting at once; SQL Server DDL
        // is transactional, so a mid-migration crash leaves no partial schema.
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);

        var lockSql = """
            declare @result int;
            exec @result = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 60000;
            if @result < 0
                throw 51000, 'Timed out acquiring the DurableStack migration lock.', 1;
            """;
        await using (var lockCommand = new SqlCommand(lockSql, connection, transaction))
        {
            lockCommand.Parameters.AddWithValue("@resource", $"durablestack_migration_{_runsTableName}");
            await lockCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        var version = await GetSchemaVersionAsync(connection, transaction, cancellationToken);

        if (version < 1)
        {
            await ExecuteMigrationStepAsync(connection, transaction, BuildInitMigrationSql(), 1, cancellationToken);
        }

        if (version < 2)
        {
            await ExecuteMigrationStepAsync(connection, transaction, $"drop table if exists {_locksTable};", 2, cancellationToken);
        }

        if (version < 3)
        {
            await ExecuteMigrationStepAsync(connection, transaction, BuildRuntimeCommandReceiptsMigrationSql(), 3, cancellationToken);
        }

        if (version < 4)
        {
            await ExecuteMigrationStepAsync(connection, transaction, BuildRuntimeCommandReceiptUploadMarkerMigrationSql(), 4, cancellationToken);
        }

        if (version < 5)
        {
            await ExecuteMigrationStepAsync(connection, transaction, BuildLeaseFencingMigrationSql(), 5, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private async Task ExecuteMigrationStepAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string sql,
        int version,
        CancellationToken cancellationToken)
    {
        await using (var migrate = new SqlCommand(sql, connection, transaction))
        {
            await migrate.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var record = new SqlCommand(
            $"if not exists (select 1 from {_migrationsTable} where version = @version) insert into {_migrationsTable} (version, applied_at_utc) values (@version, SYSUTCDATETIME());",
            connection,
            transaction))
        {
            record.Parameters.AddWithValue("@version", version);
            await record.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private async Task EnsureSchemaVersionTableAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var sql = $"""
            if object_id(N'{_migrationsTable}', N'U') is null
            begin
                create table {_migrationsTable} (
                    version int not null primary key,
                    applied_at_utc datetime2(6) not null default SYSUTCDATETIME()
                );
            end
            """;

        try
        {
            await using var command = new SqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqlException ex) when (ex.Number is 2714)
        {
            // 2714: object already exists — another worker won the create race.
        }
    }

    private async Task<int> GetSchemaVersionAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            $"select coalesce(max(version), 0) from {_migrationsTable};",
            connection,
            transaction);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt32(result, System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<int> ExecuteNonQueryAsync(string sql, CancellationToken cancellationToken, params SqlParameter[] parameters)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var command = new SqlCommand(sql, connection);
        if (parameters.Length > 0)
        {
            command.Parameters.AddRange(parameters);
        }

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static JobRunRecord MapRun(SqlDataReader reader)
    {
        return new JobRunRecord
        {
            Id = reader.GetGuid(reader.GetOrdinal("id")),
            JobName = reader.GetString(reader.GetOrdinal("job_name")),
            JobType = reader.GetString(reader.GetOrdinal("job_type")),
            Status = reader.GetString(reader.GetOrdinal("status")),
            PayloadJson = reader.IsDBNull(reader.GetOrdinal("payload_json"))
                ? null
                : reader.GetString(reader.GetOrdinal("payload_json")),
            ScheduledForUtc = AsUtcDateTimeOffset(reader, "scheduled_for_utc"),
            ScheduleSlotUtc = AsOptionalUtcDateTimeOffset(reader, "schedule_slot_utc"),
            StartedAtUtc = reader.IsDBNull(reader.GetOrdinal("started_at_utc"))
                ? null
                : AsUtcDateTimeOffset(reader, "started_at_utc"),
            CompletedAtUtc = reader.IsDBNull(reader.GetOrdinal("completed_at_utc"))
                ? null
                : AsUtcDateTimeOffset(reader, "completed_at_utc"),
            Attempt = reader.GetInt32(reader.GetOrdinal("attempt")),
            MaxAttempts = reader.GetInt32(reader.GetOrdinal("max_attempts")),
            LeaseOwner = reader.IsDBNull(reader.GetOrdinal("lease_owner"))
                ? null
                : reader.GetString(reader.GetOrdinal("lease_owner")),
            LeaseUntilUtc = reader.IsDBNull(reader.GetOrdinal("lease_until_utc"))
                ? null
                : AsUtcDateTimeOffset(reader, "lease_until_utc"),
            ErrorMessage = reader.IsDBNull(reader.GetOrdinal("error_message"))
                ? null
                : reader.GetString(reader.GetOrdinal("error_message")),
            LeaseToken = ReadOptionalGuid(reader, "lease_token"),
            FencingToken = ReadOptionalInt64(reader, "fencing_token"),
            ReclaimedExpiredLease = ReadOptionalString(reader, "previous_status") == "leased",
        };
    }

    /// <summary>
    /// Datetime parameters must be explicitly typed as datetime2: SqlClient infers the
    /// legacy datetime type (1/300s precision) for System.DateTime values, which makes
    /// equality comparisons against datetime2 columns fail for most timestamps.
    /// </summary>
    private static SqlParameter UtcDateTime2Parameter(string name, DateTime? value)
    {
        return new SqlParameter(name, SqlDbType.DateTime2) { Value = (object?)value ?? DBNull.Value };
    }

    private static DateTimeOffset AsUtcDateTimeOffset(SqlDataReader reader, string column)
    {
        var value = reader.GetDateTime(reader.GetOrdinal(column));
        return new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    }

    private static DateTimeOffset? AsOptionalUtcDateTimeOffset(SqlDataReader reader, string column)
    {
        var ordinal = TryGetOrdinal(reader, column);
        if (ordinal < 0 || reader.IsDBNull(ordinal))
        {
            return null;
        }

        var value = reader.GetDateTime(ordinal);
        return new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    }

    private static int? AsOptionalInt32(SqlDataReader reader, string column)
    {
        var ordinal = TryGetOrdinal(reader, column);
        if (ordinal < 0 || reader.IsDBNull(ordinal))
        {
            return null;
        }

        return reader.GetInt32(ordinal);
    }

    private static Core.Models.RetryBehavior? ParseRetryBehavior(SqlDataReader reader, string column)
    {
        var ordinal = TryGetOrdinal(reader, column);
        if (ordinal < 0 || reader.IsDBNull(ordinal))
        {
            return null;
        }

        var value = reader.GetString(ordinal);
        return value switch
        {
            "fixed_delay" => Core.Models.RetryBehavior.FixedDelay,
            "backoff" => Core.Models.RetryBehavior.Backoff,
            _ => null,
        };
    }

    private static string? ToRetryBehaviorValue(Core.Models.RetryBehavior? retryBehavior)
    {
        return retryBehavior switch
        {
            Core.Models.RetryBehavior.FixedDelay => "fixed_delay",
            Core.Models.RetryBehavior.Backoff => "backoff",
            _ => null,
        };
    }

    private static Guid? ReadOptionalGuid(SqlDataReader reader, string column)
    {
        var ordinal = TryGetOrdinal(reader, column);
        return ordinal < 0 || reader.IsDBNull(ordinal) ? null : reader.GetGuid(ordinal);
    }

    private static long ReadOptionalInt64(SqlDataReader reader, string column)
    {
        var ordinal = TryGetOrdinal(reader, column);
        return ordinal < 0 || reader.IsDBNull(ordinal) ? 0 : reader.GetInt64(ordinal);
    }

    private static string? ReadOptionalString(SqlDataReader reader, string column)
    {
        var ordinal = TryGetOrdinal(reader, column);
        return ordinal < 0 || reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static int TryGetOrdinal(SqlDataReader reader, string column)
    {
        for (var i = 0; i < reader.FieldCount; i++)
        {
            if (string.Equals(reader.GetName(i), column, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private string BuildInitMigrationSql()
    {
        var jobsObject = TableObjectName(_jobsTableName);
        var runsObject = TableObjectName(_runsTableName);

        var runsDueIndexName = $"ix_{_runsTableName}_due";
        var runsLeaseIndexName = $"ix_{_runsTableName}_lease";
        var runsJobNameIndexName = $"ix_{_runsTableName}_job_name";
        var runsCompletedIndexName = $"ix_{_runsTableName}_completed";
        var runsRecurringUniqueIndexName = $"ix_{_runsTableName}_recurring_slot_unique";
        var jobsDueIndexName = $"ix_{_jobsTableName}_due";

        return $"""
            if object_id(N'{jobsObject}', N'U') is null
            begin
                create table {_jobsTable} (
                    id uniqueidentifier not null primary key,
                    name nvarchar(256) not null unique,
                    job_type nvarchar(2048) not null,
                    schedule_type nvarchar(32) not null,
                    cron_expression nvarchar(128) null,
                    time_zone nvarchar(128) null,
                    enabled bit not null constraint DF_{_jobsTableName}_enabled default 1,
                    allow_concurrent_runs bit not null constraint DF_{_jobsTableName}_allow_concurrent_runs default 0,
                    retry_behavior nvarchar(32) null,
                    retry_initial_delay_seconds int null,
                    payload_json nvarchar(max) null,
                    max_attempts int not null constraint DF_{_jobsTableName}_max_attempts default 3,
                    next_run_at_utc datetime2(7) null,
                    last_run_at_utc datetime2(7) null,
                    created_at_utc datetime2(7) not null constraint DF_{_jobsTableName}_created_at_utc default SYSUTCDATETIME(),
                    updated_at_utc datetime2(7) not null constraint DF_{_jobsTableName}_updated_at_utc default SYSUTCDATETIME()
                );
            end;

            if not exists (select 1 from sys.indexes where name = N'{jobsDueIndexName}' and object_id = object_id(N'{jobsObject}'))
            begin
                create index [{jobsDueIndexName}] on {_jobsTable} (enabled, schedule_type, next_run_at_utc);
            end;

            if col_length(N'{jobsObject}', N'allow_concurrent_runs') is null
            begin
                alter table {_jobsTable} add allow_concurrent_runs bit not null constraint DF_{_jobsTableName}_allow_concurrent_runs_legacy default 0;
            end;

            if col_length(N'{jobsObject}', N'retry_behavior') is null
            begin
                alter table {_jobsTable} add retry_behavior nvarchar(32) null;
            end;

            if col_length(N'{jobsObject}', N'retry_initial_delay_seconds') is null
            begin
                alter table {_jobsTable} add retry_initial_delay_seconds int null;
            end;

            if col_length(N'{jobsObject}', N'retry_backoff_seconds') is not null
            begin
                declare @retryBackoffConstraint sysname;
                select @retryBackoffConstraint = dc.name
                from sys.default_constraints dc
                inner join sys.columns c on c.default_object_id = dc.object_id
                where dc.parent_object_id = object_id(N'{jobsObject}')
                  and c.name = N'retry_backoff_seconds';

                if @retryBackoffConstraint is not null
                begin
                    exec(N'alter table {_jobsTable} drop constraint [' + @retryBackoffConstraint + N']');
                end;

                alter table {_jobsTable} drop column retry_backoff_seconds;
            end;

            if object_id(N'{runsObject}', N'U') is null
            begin
                create table {_runsTable} (
                    id uniqueidentifier not null primary key,
                    job_id uniqueidentifier null,
                    job_name nvarchar(256) not null,
                    job_type nvarchar(2048) not null,
                    status nvarchar(32) not null,
                    payload_json nvarchar(max) null,
                    scheduled_for_utc datetime2(7) not null,
                    schedule_slot_utc datetime2(7) null,
                    started_at_utc datetime2(7) null,
                    completed_at_utc datetime2(7) null,
                    attempt int not null constraint DF_{_runsTableName}_attempt default 0,
                    max_attempts int not null constraint DF_{_runsTableName}_max_attempts default 3,
                    lease_owner nvarchar(256) null,
                    lease_until_utc datetime2(7) null,
                    error_message nvarchar(max) null,
                    error_detail nvarchar(max) null,
                    created_at_utc datetime2(7) not null constraint DF_{_runsTableName}_created_at_utc default SYSUTCDATETIME(),
                    updated_at_utc datetime2(7) not null constraint DF_{_runsTableName}_updated_at_utc default SYSUTCDATETIME(),
                    constraint FK_{_runsTableName}_job_id foreign key (job_id) references {_jobsTable} (id)
                );
            end;

            if col_length(N'{runsObject}', N'schedule_slot_utc') is null
            begin
                alter table {_runsTable} add schedule_slot_utc datetime2(7) null;
            end;

            if not exists (select 1 from sys.indexes where name = N'{runsDueIndexName}' and object_id = object_id(N'{runsObject}'))
            begin
                create index [{runsDueIndexName}] on {_runsTable} (status, scheduled_for_utc);
            end;

            if not exists (select 1 from sys.indexes where name = N'{runsLeaseIndexName}' and object_id = object_id(N'{runsObject}'))
            begin
                create index [{runsLeaseIndexName}] on {_runsTable} (lease_until_utc);
            end;

            if not exists (select 1 from sys.indexes where name = N'{runsJobNameIndexName}' and object_id = object_id(N'{runsObject}'))
            begin
                create index [{runsJobNameIndexName}] on {_runsTable} (job_name);
            end;

            if not exists (select 1 from sys.indexes where name = N'{runsCompletedIndexName}' and object_id = object_id(N'{runsObject}'))
            begin
                create index [{runsCompletedIndexName}] on {_runsTable} (status, completed_at_utc);
            end;

            if not exists (select 1 from sys.indexes where name = N'{runsRecurringUniqueIndexName}' and object_id = object_id(N'{runsObject}'))
            begin
                create unique index [{runsRecurringUniqueIndexName}] on {_runsTable} (job_name, schedule_slot_utc) where schedule_slot_utc is not null;
            end;
            """;
    }

    private string BuildRuntimeCommandReceiptsMigrationSql()
    {
        var receiptsObject = TableObjectName(_runtimeCommandReceiptsTableName);
        var leaseIndexName = $"ix_{_runtimeCommandReceiptsTableName}_lease";
        var statusIndexName = $"ix_{_runtimeCommandReceiptsTableName}_status";

        return $"""
            if object_id(N'{receiptsObject}', N'U') is null
            begin
                create table {_runtimeCommandReceiptsTable} (
                    command_id nvarchar(200) not null primary key,
                    status nvarchar(32) not null,
                    lease_owner nvarchar(256) null,
                    lease_until_utc datetime2(7) null,
                    first_received_at_utc datetime2(7) not null constraint DF_{_runtimeCommandReceiptsTableName}_first_received_at_utc default SYSUTCDATETIME(),
                    last_received_at_utc datetime2(7) not null constraint DF_{_runtimeCommandReceiptsTableName}_last_received_at_utc default SYSUTCDATETIME(),
                    recorded_at_utc datetime2(7) not null constraint DF_{_runtimeCommandReceiptsTableName}_recorded_at_utc default SYSUTCDATETIME(),
                    started_at_utc datetime2(7) null,
                    completed_at_utc datetime2(7) null,
                    run_id uniqueidentifier null,
                    error_code nvarchar(128) null,
                    error_message nvarchar(2000) null,
                    uploaded_to_platform bit not null constraint DF_{_runtimeCommandReceiptsTableName}_uploaded default 0,
                    created_at_utc datetime2(7) not null constraint DF_{_runtimeCommandReceiptsTableName}_created_at_utc default SYSUTCDATETIME(),
                    updated_at_utc datetime2(7) not null constraint DF_{_runtimeCommandReceiptsTableName}_updated_at_utc default SYSUTCDATETIME()
                );
            end;

            if not exists (select 1 from sys.indexes where name = N'{leaseIndexName}' and object_id = object_id(N'{receiptsObject}'))
            begin
                create index [{leaseIndexName}] on {_runtimeCommandReceiptsTable} (lease_until_utc);
            end;

            if not exists (select 1 from sys.indexes where name = N'{statusIndexName}' and object_id = object_id(N'{receiptsObject}'))
            begin
                create index [{statusIndexName}] on {_runtimeCommandReceiptsTable} (status);
            end;
            """;
    }

    private string BuildRuntimeCommandReceiptUploadMarkerMigrationSql()
    {
        var receiptsObject = TableObjectName(_runtimeCommandReceiptsTableName);
        var uploadedIndexName = $"ix_{_runtimeCommandReceiptsTableName}_uploaded";

        return $"""
            if col_length(N'{receiptsObject}', N'recorded_at_utc') is null
            begin
                alter table {_runtimeCommandReceiptsTable} add recorded_at_utc datetime2(7) not null constraint DF_{_runtimeCommandReceiptsTableName}_recorded_at_utc_v4 default SYSUTCDATETIME();
            end;

            if col_length(N'{receiptsObject}', N'uploaded_to_platform') is null
            begin
                alter table {_runtimeCommandReceiptsTable} add uploaded_to_platform bit not null constraint DF_{_runtimeCommandReceiptsTableName}_uploaded_v4 default 0;
            end;

            if not exists (select 1 from sys.indexes where name = N'{uploadedIndexName}' and object_id = object_id(N'{receiptsObject}'))
            begin
                create index [{uploadedIndexName}] on {_runtimeCommandReceiptsTable} (uploaded_to_platform, status, recorded_at_utc);
            end;
            """;
    }

    private string BuildLeaseFencingMigrationSql()
    {
        // Per-claim lease token plus a monotonically increasing fencing token. Existing rows
        // get a null token and fencing token 0; the next claim issues fresh values.
        var runsObject = TableObjectName(_runsTableName);
        return $"""
            if col_length(N'{runsObject}', N'lease_token') is null
            begin
                alter table {_runsTable} add lease_token uniqueidentifier null;
            end;

            if col_length(N'{runsObject}', N'fencing_token') is null
            begin
                alter table {_runsTable} add fencing_token bigint not null constraint DF_{_runsTableName}_fencing_token_v5 default 0;
            end;
            """;
    }

    private static string Qualify(string tableName)
    {
        return $"[dbo].[{tableName.Replace("]", "]]", StringComparison.Ordinal)}]";
    }

    private static string TableObjectName(string tableName)
    {
        return $"dbo.{tableName}";
    }
}
