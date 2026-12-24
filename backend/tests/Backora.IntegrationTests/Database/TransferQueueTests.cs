using System.Net;
using System.Net.Http.Json;
using Backora.Application.Abstractions;
using Backora.Application.Backups;
using Backora.Contracts.V1;
using Backora.Domain;
using Backora.Domain.Backups;
using Backora.Domain.Infrastructure;
using Backora.Domain.Operations;
using Backora.Infrastructure.Persistence;
using Backora.IntegrationTests.Infrastructure;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Backora.IntegrationTests.Database;

/// <summary>Uploads free the backup share, so they go before DR copies; earlier backups being checked again never hold up scheduled ones.</summary>
[Collection(PostgresCollection.Name)]
public sealed class TransferQueueTests(PostgresContainer pg) : IAsyncLifetime
{
    private BackoraApiFactory _factory = null!;

    public async Task InitializeAsync()
    {
        _factory = new BackoraApiFactory(await pg.CreateDatabaseAsync("queue"));
        _ = _factory.Server;
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    private static async Task<(BackupJob Job, S3Destination Dest)> SeedAsync(BackoraDbContext db)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var server = new Server { Name = "srv-" + suffix, Host = "10.1.1.1", SshUser = "root" };
        var template = new ScriptTemplate { Name = "tpl-" + suffix, Category = "MariaDB", Script = "echo hi" };
        var dest = new S3Destination { Name = "ecs-" + suffix, Endpoint = "https://ecs.example", Region = "r", Bucket = "b1", AccessKeyId = "a", SecretKeyCiphertext = "x" };
        db.AddRange(server, template, dest);
        await db.SaveChangesAsync();
        var job = new BackupJob { Name = "job-" + suffix, Category = "MariaDB", ScriptTemplateId = template.Id, ServerId = server.Id, Status = JobStatus.Active };
        db.Add(job);
        await db.SaveChangesAsync();
        return (job, dest);
    }

    private static BackupRun Run(BackupJob job, RunStatus status, int minutesAgo = 5) => new()
    {
        BackupJobId = job.Id, ServerId = job.ServerId, JobName = job.Name, Category = job.Category, TemplateName = "t", Status = status,
        NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo),
    };

    private static OffloadRun Copy(BackupRun run, S3Destination dest, OffloadStatus status, int minutesAgo, long? source = null) => new()
    {
        BackupRunId = run.Id, BackupJobId = run.BackupJobId, ServerId = run.ServerId, S3DestinationId = dest.Id, JobName = run.JobName, SourceOffloadRunId = source,
        SourcePath = "/x", RemotePrefix = "p/", Status = status, NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo),
    };

    [Fact]
    public async Task Uploads_go_before_dr_copies_which_only_get_their_own_slots()
    {
        var copies = new List<long>(); var uploads = new List<long>(); long adopted = 0;
        await _factory.WithDbAsync(async db =>
        {
            for (var i = 0; i < 4; i++)
            {
                var (job, dest) = await SeedAsync(db);
                var (_, other) = await SeedAsync(db);
                var run = Run(job, RunStatus.Completed);
                db.Add(run);
                await db.SaveChangesAsync();
                var done = Copy(run, dest, OffloadStatus.Completed, 90);
                db.Add(done);
                await db.SaveChangesAsync();
                var dr = Copy(run, other, i == 3 ? OffloadStatus.Running : OffloadStatus.Pending, 60 - i, done.Id);   // older than every upload
                var next = Run(job, RunStatus.Completed);
                db.AddRange(dr, next);
                await db.SaveChangesAsync();
                var upload = Copy(next, dest, OffloadStatus.Pending, 10 - i);
                db.Add(upload);
                await db.SaveChangesAsync();
                if (i == 3) adopted = dr.Id; else copies.Add(dr.Id);
                uploads.Add(upload.Id);
            }
        });
        var leases = _factory.Services.GetRequiredService<ILeaseStore>();
        var order = new List<long>();
        while (await leases.ClaimNextAsync(OperationKinds.Offload, "w", TimeSpan.FromMinutes(5), CancellationToken.None) is { } id) order.Add(id);

        order[0].Should().Be(adopted, "a copy already under way is picked up again first");
        order.Skip(1).Take(4).Should().Equal(uploads, "then uploads, oldest first");
        order.Skip(5).Should().Equal([copies[0]], "two DR copies at a time (the default), one of them already under way");

        await leases.ReleaseAsync(OperationKinds.Offload, adopted, "w", CancellationToken.None);
        await _factory.WithDbAsync(db => db.OffloadRuns.Where(o => o.Id == adopted).ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, OffloadStatus.Completed)));
        (await leases.ClaimNextAsync(OperationKinds.Offload, "w", TimeSpan.FromMinutes(5), CancellationToken.None)).Should().Be(copies[1], "a slot is free again");
    }

    [Fact]
    public async Task A_backup_checked_again_does_not_block_the_jobs_next_backup_and_waits_behind_it()
    {
        long scheduled = 0; var rechecks = new List<long>();
        await _factory.WithDbAsync(async db =>
        {
            var (job, _) = await SeedAsync(db);
            for (var i = 0; i < 3; i++)
            {
                var old = Run(job, RunStatus.Failed, 600 - i);
                old.ExitCode = 0;
                old.CheckAgain([$"{job.Name}-{i}"], "admin", DateTimeOffset.UtcNow.AddMinutes(-60 + i), TimeSpan.FromDays(1));
                db.Add(old);
                await db.SaveChangesAsync();
                rechecks.Add(old.Id);
            }
            (await RunFactory.HasActiveRunAsync(db, job.Id, CancellationToken.None)).Should().BeFalse("nothing runs on the server for them");
            var run = Run(job, RunStatus.Pending, 1);
            db.Add(run);
            await db.SaveChangesAsync();
            scheduled = run.Id;
            db.Add(Run(job, RunStatus.Pending));
            await db.Invoking(d => d.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>("two real backups of a job never run at once");
        });
        var leases = _factory.Services.GetRequiredService<ILeaseStore>();
        var order = new List<long>();
        while (await leases.ClaimNextAsync(OperationKinds.Backup, "w", TimeSpan.FromMinutes(5), CancellationToken.None) is { } id) order.Add(id);
        order.Should().Equal([scheduled, rechecks[0], rechecks[1]], "scheduled backups first, then two re-checks at a time");
    }

    [Fact]
    public async Task Failed_runs_whose_script_succeeded_are_queued_for_another_check_and_nothing_else_is()
    {
        long failedScript = 0, finished = 0, unknown = 0, cleared = 0;
        await _factory.WithDbAsync(async db =>
        {
            var (job, _) = await SeedAsync(db);
            BackupRun Make(int exit, bool named)
            {
                var r = Run(job, RunStatus.Failed); r.ExitCode = exit; r.FailureClass = FailureClass.NoArtifacts; r.CompletedAt = DateTimeOffset.UtcNow.AddDays(-2);
                if (named) r.AppendLogLine(DateTimeOffset.UtcNow, $"INFO - Backup completed: /share/{job.Name}-2026-12-22_01 (1G in 9s)");
                return r;
            }
            var a = Make(1, true); var b = Make(0, true); var c = Make(0, false); var d = Make(0, true);
            d.DismissedAt = DateTimeOffset.UtcNow; d.DismissedBy = "admin";
            db.AddRange(a, b, c, d);
            await db.SaveChangesAsync();
            (failedScript, finished, unknown, cleared) = (a.Id, b.Id, c.Id, d.Id);
        });
        var admin = await _factory.AdminClientAsync();
        var runs = (await admin.GetFromJsonAsync<PagedResult<RunSummaryDto>>("/api/v1/runs?status=Failed&pageSize=200"))!.Items;
        runs.Single(r => r.Id == failedScript).CanCheckAgain.Should().BeFalse();
        runs.Single(r => r.Id == finished).CanCheckAgain.Should().BeTrue();
        (await admin.PostAsJsonAsync($"/api/v1/runs/{failedScript}/check-again", new { })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await admin.PostAsJsonAsync($"/api/v1/runs/{unknown}/check-again", new { })).StatusCode.Should().Be(HttpStatusCode.Conflict, "its log names no output");

        (await (await admin.PostAsJsonAsync("/api/v1/runs/check-again", new { })).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<CheckedAgainResponse>())!.Count.Should().Be(1);
        await _factory.WithDbAsync(async db =>
        {
            (await db.BackupRuns.SingleAsync(x => x.Id == finished)).Should().Match<BackupRun>(r => r.Status == RunStatus.Verifying && r.RecheckRequestedAt != null && r.Outputs!.EndsWith("-2026-12-22_01"));
            (await db.BackupRuns.SingleAsync(x => x.Id == cleared)).Status.Should().Be(RunStatus.Failed, "cleared runs are a separate request");
        });
        var active = (await admin.GetFromJsonAsync<PagedResult<RunSummaryDto>>("/api/v1/runs?active=true&pageSize=200"))!.Items;
        active.Select(r => r.Id).Should().Contain(finished, "a backup being verified is in progress").And.NotContain([failedScript, unknown, cleared]);
        (await (await admin.PostAsJsonAsync("/api/v1/runs/check-again?cleared=true", new { })).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<CheckedAgainResponse>())!.Count.Should().Be(1);
    }

    [Fact]
    public async Task Recovery_points_are_listed_by_the_age_of_their_data()
    {
        long recovered = 0, newest = 0;
        await _factory.WithDbAsync(async db =>
        {
            var (job, dest) = await SeedAsync(db);
            var (oldRun, newRun) = (Run(job, RunStatus.Completed), Run(job, RunStatus.Completed));
            db.AddRange(oldRun, newRun);
            await db.SaveChangesAsync();
            var a = Copy(newRun, dest, OffloadStatus.Completed, 5); a.CompletedAt = DateTimeOffset.UtcNow.AddHours(-3);
            var b = Copy(oldRun, dest, OffloadStatus.Completed, 5); b.CompletedAt = DateTimeOffset.UtcNow; b.BackupTakenAt = DateTimeOffset.UtcNow.AddDays(-2);
            db.AddRange(a, b);
            await db.SaveChangesAsync();
            (newest, recovered) = (a.Id, b.Id);
        });
        var admin = await _factory.AdminClientAsync();
        var points = (await admin.GetFromJsonAsync<PagedResult<OffloadSummaryDto>>("/api/v1/recovery-points"))!.Items;
        points.Select(p => p.Id).Should().Equal([newest, recovered], "a backup recovered from the share must not pass for the newest one");
        points[1].PointAt.Should().BeCloseTo(DateTimeOffset.UtcNow.AddDays(-2), TimeSpan.FromMinutes(1));
    }
}
