using Npgsql;

namespace Stampeded.Tests;

// Covers the upstream 0.5-0.11 additions as a .NET consumer observes them. Operator actions that the
// C ABI does not export (pause, cancel, resurrect) run the exact SQL of the upstream Rust Queue methods.
public sealed class UpstreamFeatureTests
{
    internal static Task PauseAsync(Database database, string queue) => database.ExecuteAsync($"""
        INSERT INTO stampeded_queue_policies (queue, paused) VALUES ('{queue}', true)
        ON CONFLICT (queue) DO UPDATE SET paused = true, updated_at = now()
        """);

    internal static Task ResumeAsync(Database database, string queue) => database.ExecuteAsync($"""
        UPDATE stampeded_queue_policies SET paused = false, updated_at = now()
        WHERE queue = '{queue}' AND paused
        """);

    private static async Task<bool> CancelAsync(Database database, string queue, Guid id) =>
        await database.AffectedAsync("""
            UPDATE stampeded_jobs
               SET state = 'cancelled', failure_kind = 'cancelled', finished_at = now(), dedup_scope = NULL
             WHERE queue = $1 AND id = $2 AND state = ANY(ARRAY['available', 'retryable'])
            """, queue, id) == 1;

    private static async Task<bool> ResurrectAsync(Database database, string queue, Guid id) =>
        await database.AffectedAsync("""
            UPDATE stampeded_jobs
               SET state = 'available', attempt = 0, interruptions = 0, deferrals = 0,
                   failure_kind = NULL, last_error = NULL, finished_at = NULL, scheduled_at = now()
             WHERE queue = $1 AND id = $2 AND state = ANY(ARRAY['discarded', 'cancelled'])
            """, queue, id) == 1;

    private static Guid Enqueue(Database database, string queue = "mail", string? uniqueKey = null, short maxAttempts = 25) =>
        database.Client.Enqueue(new EnqueueRequest<object>
        {
            Queue = queue,
            TaskName = "report",
            Arguments = new { account_id = 7 },
            Options = new() { UniqueKey = uniqueKey, MaxAttempts = maxAttempts }
        }).JobId!.Value;

    private static StampededPuller Puller(StampededClient client, params string[] queues) => client.StartPuller(new()
    {
        Queues = queues.Length == 0 ? ["mail"] : queues,
        MaxLeases = 1,
        BatchSize = 1,
        PollInterval = TimeSpan.FromMilliseconds(20),
        HeartbeatInterval = TimeSpan.FromMilliseconds(100)
    });

    private static async Task<Guid> FireAsync(Database database, string key)
    {
        var id = await database.ScalarAsync<object>(
            "SELECT stampeded_fire_schedule($1, now() + interval '1 hour')", key);
        return Assert.IsType<Guid>(id);
    }

    // Schema 1-9 ledger and columns.

    [PostgresFact]
    public async Task FreshInstallRecordsAllNineMigrationsAndTheirNewColumns()
    {
        await using var database = await Database.CreateAsync();
        var migrations = await database.ScalarAsync<long[]>("SELECT array_agg(version ORDER BY version) FROM stampeded_migrations");
        Assert.Equal(Enumerable.Range(1, 9).Select(version => (long)version), migrations);
        Assert.Equal(9, await database.ScalarAsync<int>("SELECT version FROM stampeded_schema"));
        Assert.Equal(4L, await database.ScalarAsync<long>("""
            SELECT count(*) FROM information_schema.columns
            WHERE table_schema = current_schema() AND (table_name, column_name) IN (
                ('stampeded_queue_policies', 'paused'), ('stampeded_schedules', 'max_attempts'),
                ('stampeded_schedules', 'max_interruptions'), ('stampeded_schedules', 'expire_seconds'))
            """));
    }

    [PostgresFact]
    public async Task LeaseSnapshotsExposeInterruptionAndDeferralBudgets()
    {
        await using var database = await Database.CreateAsync();
        Enqueue(database);
        using var puller = Puller(database.Client);
        using (var first = Assert.IsType<JobLease>(puller.Next(TimeSpan.FromSeconds(3))))
        {
            Assert.Equal(0, first.Job.Interruptions);
            Assert.Equal(1, first.Job.MaxInterruptions);
            Assert.Equal(0, first.Job.Deferrals);
            Assert.Equal(100, first.Job.MaxDeferrals);
        } // Disposed without an outcome: one interruption.
        using var second = Assert.IsType<JobLease>(puller.Next(TimeSpan.FromSeconds(3)));
        Assert.Equal(1, second.Job.Interruptions);
        second.Complete();
    }

    // Schema 7: queue pause.

    [PostgresFact]
    public async Task APausedQueueAcceptsJobsButHandsOutNothingUntilResumed()
    {
        await using var database = await Database.CreateAsync();
        await PauseAsync(database, "mail");
        var id = Enqueue(database);
        using var puller = Puller(database.Client);
        Assert.Null(puller.Next(TimeSpan.FromMilliseconds(300)));
        var row = await database.ReadAsync(id);
        Assert.Equal("available", row.GetProperty("state").GetString());
        Assert.Equal(0, row.GetProperty("attempt").GetInt32());

        await ResumeAsync(database, "mail");
        using var lease = Assert.IsType<JobLease>(puller.Next(TimeSpan.FromSeconds(3)));
        Assert.Equal(id, lease.Job.Id);
        Assert.Equal(1, lease.Job.Attempt);
        lease.Complete();
        await database.WaitForAsync(id, "completed");
    }

    [PostgresFact]
    public async Task PausingOneQueueDoesNotStarveAWildcardPullersOtherQueues()
    {
        await using var database = await Database.CreateAsync();
        await database.ExecuteAsync("SELECT stampeded_create_queue('other')");
        await PauseAsync(database, "mail");
        var frozen = Enqueue(database, "mail");
        var live = Enqueue(database, "other");
        using var puller = Puller(database.Client, "*");
        using (var lease = Assert.IsType<JobLease>(puller.Next(TimeSpan.FromSeconds(3))))
        {
            Assert.Equal(live, lease.Job.Id);
            lease.Complete();
        }
        Assert.Null(puller.Next(TimeSpan.FromMilliseconds(300)));
        Assert.Equal("available", (await database.ReadAsync(frozen)).GetProperty("state").GetString());
    }

    [PostgresFact]
    public async Task PausingDoesNotInterruptALeaseAlreadyHeld()
    {
        await using var database = await Database.CreateAsync();
        var id = Enqueue(database);
        using var puller = Puller(database.Client);
        using var lease = Assert.IsType<JobLease>(puller.Next(TimeSpan.FromSeconds(3)));
        await PauseAsync(database, "mail");
        lease.Context.Checkpoint(new { page = 3 });
        lease.Complete();
        await database.WaitForAsync(id, "completed");
    }

    [PostgresFact]
    public async Task PauseIsIdempotentAndKeepsTheQueuesOtherPolicy()
    {
        await using var database = await Database.CreateAsync();
        Assert.False(await database.ScalarAsync<bool>("SELECT stampeded_queue_paused('mail')"));
        await database.ExecuteAsync("INSERT INTO stampeded_queue_policies (queue, max_running) VALUES ('mail', 5)");
        await PauseAsync(database, "mail");
        await PauseAsync(database, "mail");
        Assert.True(await database.ScalarAsync<bool>("SELECT stampeded_queue_paused('mail')"));
        Assert.False(await database.ScalarAsync<bool>("SELECT stampeded_queue_paused('other')"));
        Assert.Equal(5, await database.ScalarAsync<int>("SELECT max_running FROM stampeded_queue_policies WHERE queue = 'mail'"));
        await ResumeAsync(database, "mail");
        await ResumeAsync(database, "mail");
        Assert.False(await database.ScalarAsync<bool>("SELECT stampeded_queue_paused('mail')"));
    }

    [PostgresFact]
    public async Task SchedulesKeepFiringIntoAPausedQueue()
    {
        await using var database = await Database.CreateAsync();
        await PauseAsync(database, "mail");
        await database.ExecuteAsync("""
            INSERT INTO stampeded_schedules (key, queue, task, interval_secs, next_run_at)
            VALUES ('paused-report', 'mail', 'report', 60, now() - interval '1 minute')
            """);
        var id = await FireAsync(database, "paused-report");
        using var puller = Puller(database.Client);
        Assert.Null(puller.Next(TimeSpan.FromMilliseconds(300)));
        await ResumeAsync(database, "mail");
        using var lease = Assert.IsType<JobLease>(puller.Next(TimeSpan.FromSeconds(3)));
        Assert.Equal(id, lease.Job.Id);
        lease.Complete();
    }

    // Schema 8: schedule job limits.

    [PostgresFact]
    public async Task ScheduledJobsCarryTheirSchedulesLimitsIntoTheLease()
    {
        await using var database = await Database.CreateAsync();
        await database.ExecuteAsync("""
            INSERT INTO stampeded_schedules (key, queue, task, interval_secs, max_attempts, max_interruptions, expire_seconds)
            VALUES ('nightly', 'mail', 'report', 86400, 3, 0, 120)
            """);
        var id = await FireAsync(database, "nightly");
        using var puller = Puller(database.Client);
        using var lease = Assert.IsType<JobLease>(puller.Next(TimeSpan.FromSeconds(3)));
        Assert.Equal(id, lease.Job.Id);
        Assert.Equal(3, lease.Job.MaxAttempts);
        Assert.Equal(0, lease.Job.MaxInterruptions);
        Assert.Equal(120, lease.Job.ExpireSeconds);
        lease.Complete();
    }

    [PostgresFact]
    public async Task SchedulesWithoutLimitsKeepTheOldJobDefaults()
    {
        await using var database = await Database.CreateAsync();
        await database.ExecuteAsync("""
            INSERT INTO stampeded_schedules (key, queue, task, interval_secs) VALUES ('legacy', 'mail', 'report', 60)
            """);
        var id = await FireAsync(database, "legacy");
        var row = await database.ReadAsync(id);
        Assert.Equal(25, row.GetProperty("max_attempts").GetInt32());
        Assert.Equal(1, row.GetProperty("max_interruptions").GetInt32());
        Assert.Equal(3600, row.GetProperty("expire_seconds").GetInt32());
    }

    [PostgresFact]
    public async Task AScheduleWithZeroInterruptionsDiscardsOnTheFirstWorkerLoss()
    {
        await using var database = await Database.CreateAsync();
        await database.ExecuteAsync("""
            INSERT INTO stampeded_schedules (key, queue, task, interval_secs, max_interruptions)
            VALUES ('fragile', 'mail', 'report', 60, 0)
            """);
        var id = await FireAsync(database, "fragile");
        using var puller = Puller(database.Client);
        Assert.IsType<JobLease>(puller.Next(TimeSpan.FromSeconds(3))).Dispose();
        var row = await database.WaitForAsync(id, "discarded");
        Assert.Equal(1, row.GetProperty("interruptions").GetInt32());
    }

    [PostgresFact]
    public async Task AScheduledAttemptBudgetIsEnforcedOnTheLease()
    {
        await using var database = await Database.CreateAsync();
        await database.ExecuteAsync("""
            INSERT INTO stampeded_schedules (key, queue, task, interval_secs, max_attempts)
            VALUES ('once', 'mail', 'report', 60, 1)
            """);
        var id = await FireAsync(database, "once");
        using var puller = Puller(database.Client);
        Assert.IsType<JobLease>(puller.Next(TimeSpan.FromSeconds(3))).Fail("no retries", TimeSpan.Zero);
        var row = await database.WaitForAsync(id, "discarded");
        Assert.Equal(1, row.GetProperty("attempt").GetInt32());
    }

    [PostgresTheory]
    [InlineData("max_attempts", 0)]
    [InlineData("max_interruptions", -1)]
    [InlineData("expire_seconds", 0)]
    public async Task ScheduleLimitsRejectOutOfRangeValues(string column, int value)
    {
        await using var database = await Database.CreateAsync();
        var exception = await Assert.ThrowsAsync<PostgresException>(() => database.ExecuteAsync($"""
            INSERT INTO stampeded_schedules (key, queue, task, interval_secs, {column})
            VALUES ('bad', 'mail', 'report', 60, {value})
            """));
        Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
    }

    // Schema 6: unknown schedule time zones.

    [PostgresFact]
    public async Task AnUnknownTimeZoneFiresInUtcWithoutBlockingOtherSchedules()
    {
        await using var database = await Database.CreateAsync();
        await database.ExecuteAsync("""
            INSERT INTO stampeded_schedules (key, queue, task, interval_secs, dst_policy, timezone, next_run_at)
            VALUES ('a-mistyped', 'mail', 'report', 60, 'wall_clock', 'Mars/Olympus_Mons', '2026-03-29T01:30:00Z'),
                   ('b-healthy', 'mail', 'report', 60, 'wall_clock', 'Europe/Paris', '2026-03-29T01:30:00Z')
            """);
        // One statement, as a scheduler tick: before schema 6 the bad zone rolled back both.
        Assert.Equal(2L, await database.ScalarAsync<long>("""
            SELECT count(stampeded_fire_schedule(key, next_run_at + interval '1 day'))
            FROM stampeded_schedules
            """));
        Assert.Equal("2026-03-29 01:30", await database.ScalarAsync<string>(
            "SELECT occurrence_token FROM stampeded_cron_occurrences WHERE cron_key = 'a-mistyped'"));
        Assert.Equal("2026-03-29 03:30", await database.ScalarAsync<string>(
            "SELECT occurrence_token FROM stampeded_cron_occurrences WHERE cron_key = 'b-healthy'"));

        // The same UTC occurrence fires only once.
        await database.ExecuteAsync("UPDATE stampeded_schedules SET next_run_at = '2026-03-29T01:30:00Z' WHERE key = 'a-mistyped'");
        Assert.IsType<DBNull>(await database.ScalarAsync<object>(
            "SELECT stampeded_fire_schedule('a-mistyped', now() + interval '1 hour')"));
        Assert.Equal(1L, await database.ScalarAsync<long>(
            "SELECT count(*) FROM stampeded_jobs j JOIN stampeded_cron_occurrences o ON o.job_id = j.id WHERE o.cron_key = 'a-mistyped'"));
    }

    // Schema 9: concurrent queue provisioning.

    [PostgresFact]
    public async Task ConcurrentProvisioningOfOneQueueSucceedsAndCreatesOnePartition()
    {
        await using var database = await Database.CreateAsync();
        using var start = new ManualResetEventSlim();
        var calls = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            await using var connection = await database.DataSource.OpenConnectionAsync();
            start.Wait();
            await using var command = new NpgsqlCommand("SELECT stampeded_create_queue('burst')", connection);
            await command.ExecuteNonQueryAsync();
        })).ToArray();
        start.Set();
        await Task.WhenAll(calls);

        Assert.Equal(1L, await database.ScalarAsync<long>("""
            SELECT count(*) FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid
            WHERE i.inhparent = 'stampeded_jobs'::regclass AND c.relname = 'stampeded_jobs_burst'
            """));
        Assert.Equal(1L, await database.ScalarAsync<long>("""
            SELECT count(*) FROM pg_trigger
            WHERE tgrelid = 'stampeded_jobs_burst'::regclass AND tgname = 'stampeded_notify_insert_trg'
            """));
        var id = Enqueue(database, "burst");
        using var puller = Puller(database.Client, "burst");
        using var lease = Assert.IsType<JobLease>(puller.Next(TimeSpan.FromSeconds(3)));
        Assert.Equal(id, lease.Job.Id);
        lease.Complete();
    }

    [PostgresFact]
    public async Task DifferentQueuesProvisionInParallel()
    {
        await using var database = await Database.CreateAsync();
        var names = Enumerable.Range(0, 8).Select(i => $"parallel_{i}").ToArray();
        await Task.WhenAll(names.Select(async name =>
        {
            await using var connection = await database.DataSource.OpenConnectionAsync();
            await using var command = new NpgsqlCommand("SELECT stampeded_create_queue($1)", connection);
            command.Parameters.AddWithValue(name);
            await command.ExecuteNonQueryAsync();
        }));
        foreach (var name in names)
            Assert.True(await database.ScalarAsync<bool>("SELECT to_regclass($1) IS NOT NULL", $"stampeded_jobs_{name}"));
    }

    // Lifecycle: cancel and resurrect.

    [PostgresFact]
    public async Task CancellingAnAvailableJobFreesItsUniqueKeyAndItIsNeverPulled()
    {
        await using var database = await Database.CreateAsync();
        var id = Enqueue(database, uniqueKey: "report:7");
        Assert.False(database.Client.Enqueue(new EnqueueRequest<object>
        {
            Queue = "mail",
            TaskName = "report",
            Arguments = new { },
            Options = new() { UniqueKey = "report:7" }
        }).Enqueued);
        Assert.True(await CancelAsync(database, "mail", id));
        var row = await database.ReadAsync(id);
        Assert.Equal("cancelled", row.GetProperty("state").GetString());
        Assert.True(JobLifecycle.CanApply(JobState.Available, JobEvents.Cancel));

        var replacement = Enqueue(database, uniqueKey: "report:7");
        using var puller = Puller(database.Client);
        using var lease = Assert.IsType<JobLease>(puller.Next(TimeSpan.FromSeconds(3)));
        Assert.Equal(replacement, lease.Job.Id);
        lease.Complete();
        Assert.Null(puller.Next(TimeSpan.FromMilliseconds(200)));
    }

    [PostgresFact]
    public async Task ARetryableJobCanBeCancelledBeforeItsBackoffEnds()
    {
        await using var database = await Database.CreateAsync();
        var id = Enqueue(database);
        using var puller = Puller(database.Client);
        Assert.IsType<JobLease>(puller.Next(TimeSpan.FromSeconds(3))).Fail("later", TimeSpan.FromHours(1));
        await database.WaitForAsync(id, "retryable");
        Assert.True(await CancelAsync(database, "mail", id));
        await database.WaitForAsync(id, "cancelled");
    }

    [PostgresFact]
    public async Task CancelLeavesARunningLeaseToItsWorker()
    {
        await using var database = await Database.CreateAsync();
        var id = Enqueue(database);
        using var puller = Puller(database.Client);
        using var lease = Assert.IsType<JobLease>(puller.Next(TimeSpan.FromSeconds(3)));
        Assert.False(await CancelAsync(database, "mail", id));
        Assert.False(JobLifecycle.CanApply(lease.Job.State, JobEvents.Cancel));
        lease.Complete();
        await database.WaitForAsync(id, "completed");
    }

    [PostgresFact]
    public async Task ResurrectRunsADiscardedJobAgainWithAFreshBudget()
    {
        await using var database = await Database.CreateAsync();
        var id = Enqueue(database, maxAttempts: 1);
        using var puller = Puller(database.Client);
        Assert.IsType<JobLease>(puller.Next(TimeSpan.FromSeconds(3))).Fail("downstream gone", TimeSpan.Zero);
        var discarded = await database.WaitForAsync(id, "discarded");
        Assert.Equal(1, discarded.GetProperty("attempt").GetInt32());
        Assert.True(JobLifecycle.TryApply(JobState.Discarded, JobEvents.Resurrect, out var next));
        Assert.Equal(JobState.Available, next);

        Assert.True(await ResurrectAsync(database, "mail", id));
        var revived = await database.ReadAsync(id);
        Assert.Equal("available", revived.GetProperty("state").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, revived.GetProperty("last_error").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, revived.GetProperty("finished_at").ValueKind);

        using var lease = Assert.IsType<JobLease>(puller.Next(TimeSpan.FromSeconds(3)));
        Assert.Equal(id, lease.Job.Id);
        Assert.Equal(1, lease.Job.Attempt);
        Assert.Null(lease.Job.LastError);
        lease.Complete();
        await database.WaitForAsync(id, "completed");
    }

    [PostgresFact]
    public async Task ResurrectResetsInterruptionsAndRevivesACancelledJob()
    {
        await using var database = await Database.CreateAsync();
        await database.ExecuteAsync("""
            INSERT INTO stampeded_schedules (key, queue, task, interval_secs, max_interruptions)
            VALUES ('fragile', 'mail', 'report', 60, 0)
            """);
        var interrupted = await FireAsync(database, "fragile");
        // Cancelled before any puller starts, so it can never be prefetched.
        var cancelled = Enqueue(database);
        Assert.True(await CancelAsync(database, "mail", cancelled));
        using var puller = Puller(database.Client);
        using (var first = Assert.IsType<JobLease>(puller.Next(TimeSpan.FromSeconds(3))))
            Assert.Equal(interrupted, first.Job.Id);
        await database.WaitForAsync(interrupted, "discarded");

        Assert.True(await ResurrectAsync(database, "mail", interrupted));
        Assert.True(await ResurrectAsync(database, "mail", cancelled));
        Assert.Equal(0, (await database.ReadAsync(interrupted)).GetProperty("interruptions").GetInt32());

        var seen = new HashSet<Guid>();
        for (var i = 0; i < 2; i++)
        {
            using var lease = Assert.IsType<JobLease>(puller.Next(TimeSpan.FromSeconds(3)));
            Assert.Equal(0, lease.Job.Interruptions);
            seen.Add(lease.Job.Id);
            lease.Complete();
        }
        Assert.Equal(new[] { interrupted, cancelled }.Order(), seen.Order());
    }

    [PostgresFact]
    public async Task ACompletedJobCannotBeResurrected()
    {
        await using var database = await Database.CreateAsync();
        var id = Enqueue(database);
        using var puller = Puller(database.Client);
        Assert.IsType<JobLease>(puller.Next(TimeSpan.FromSeconds(3))).Complete();
        await database.WaitForAsync(id, "completed");
        Assert.False(await ResurrectAsync(database, "mail", id));
        Assert.False(JobLifecycle.CanApply(JobState.Completed, JobEvents.Resurrect));
        Assert.Equal("completed", (await database.ReadAsync(id)).GetProperty("state").GetString());
    }

    // Claim rounds take turns across explicitly listed queues.

    [PostgresFact]
    public async Task AMultiQueuePullerTakesTurnsBetweenQueues()
    {
        await using var database = await Database.CreateAsync();
        await database.ExecuteAsync("SELECT stampeded_create_queue('other')");
        for (var i = 0; i < 3; i++)
        {
            Enqueue(database, "mail");
            Enqueue(database, "other");
        }
        using var puller = Puller(database.Client, "mail", "other");
        var order = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            using var lease = Assert.IsType<JobLease>(puller.Next(TimeSpan.FromSeconds(3)));
            order.Add(lease.Job.Queue);
            lease.Complete();
        }
        Assert.Equal(3, order.Count(queue => queue == "mail"));
        Assert.NotEqual(order[0], order[1]);
    }
}
