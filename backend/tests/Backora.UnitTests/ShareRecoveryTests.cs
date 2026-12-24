using System.Diagnostics;
using Backora.Application.Abstractions;
using Backora.Application.Execution;
using Backora.Application.Operations;
using Backora.Domain;
using Backora.Domain.Backups;
using Backora.Domain.Common;
using FluentAssertions;
using Xunit;

namespace Backora.UnitTests;

/// <summary>
/// After a reboot of the execution host its NFS mounts can be missing: finished backups must wait for the share (or be
/// picked up later without running again), and copies must never land on the host's own disk.
/// </summary>
public class ShareRecoveryTests
{
    private static bool CanRun => OperatingSystem.IsLinux() && File.Exists("/usr/bin/flock");
    private static bool HasZstd => CanRun && File.Exists("/usr/bin/zstd");

    private static async Task<(int Code, string Out)> BashAsync(string command, string? cwd = null)
    {
        using var p = Process.Start(new ProcessStartInfo("/bin/bash", ["-c", command]) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = cwd ?? "/" })!;
        var stdout = await p.StandardOutput.ReadToEndAsync();
        var stderr = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, stdout + stderr);
    }

    private static BackupRun Failed(FailureClass why, int? exit = 0)
    {
        var run = new BackupRun { JobName = "orders-db", Status = RunStatus.Verifying, ExitCode = exit };
        run.Fail(why, "produced no files", DateTimeOffset.UtcNow);
        return run;
    }

    [Fact]
    public void A_backup_whose_script_succeeded_goes_back_to_verification_without_running_again()
    {
        var run = Failed(FailureClass.NoArtifacts);
        var finished = run.CompletedAt;
        run.DismissedAt = DateTimeOffset.UtcNow; run.DismissedBy = "someone";
        run.CheckAgain(["orders-db-2026-12-22_01"], "admin", DateTimeOffset.UtcNow, TimeSpan.FromDays(1));
        run.Status.Should().Be(RunStatus.Verifying);
        run.FailureClass.Should().Be(FailureClass.None);
        run.Should().Match<BackupRun>(r => r.ErrorMessage == null && r.DismissedAt == null && r.Outputs == "orders-db-2026-12-22_01");
        run.Log.Should().Contain("not run again");

        // Nothing to recover: failed as before and out of the way again; the time the backup finished never changes.
        run.RefuseCheck("deleted", DateTimeOffset.UtcNow.AddHours(1));
        run.Status.Should().Be(RunStatus.Failed);
        run.DismissedAt.Should().NotBeNull();
        run.CompletedAt.Should().Be(finished);
        run.CanCheckAgain.Should().BeTrue();
    }

    [Fact]
    public void A_recovered_backup_is_as_old_as_its_data()
    {
        var run = Failed(FailureClass.NoArtifacts);
        var finished = run.CompletedAt;
        run.CheckAgain(["orders-db-1"], null, DateTimeOffset.UtcNow.AddDays(2), TimeSpan.FromDays(1));
        run.TransitionTo(RunStatus.Completed, DateTimeOffset.UtcNow.AddDays(2));
        run.CompletedAt.Should().Be(finished);
    }

    [Fact]
    public void A_backup_with_a_missing_or_changed_output_is_not_recoverable()
    {
        var finished = DateTimeOffset.FromUnixTimeSeconds(1_798_000_000);
        string? Why(string listing, params string[] outputs) => BackupRunProcessor.Unrecoverable(listing, outputs, finished, "/share/db");
        Why("1797999990\tdb-1\n-\tdb-1.tar\n", "db-1", "db-1.tar").Should().BeNull();
        Why("1797999990\tdb-1\n", "db-1", "db-1.tar").Should().Contain("db-1.tar: no longer in");
        Why("1798090000\tdb-1\n", "db-1").Should().Contain("after it finished", "somebody deleted pg_wal.tar to save space");
        Why("", "db-1").Should().Contain("no longer in");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(null)]
    public void A_backup_whose_script_failed_cannot_be_checked_again(int? exit)
    {
        var run = Failed(FailureClass.ScriptError, exit);
        run.CanCheckAgain.Should().BeFalse();
        run.Invoking(r => r.CheckAgain(["x"], null, DateTimeOffset.UtcNow, TimeSpan.FromDays(1))).Should().Throw<InvalidStateTransitionException>();
    }

    [Fact]
    public void Outputs_are_read_from_the_log_of_older_runs_and_only_the_jobs_own_ones()
    {
        const string log = """
            2026-12-22 21:06:58 - INFO - Extra files saved: orders-db-2026-12-22_20-files.tar (3M)
            2026-12-22 21:06:58 - INFO - Backup completed: /share/orders-db-2026-12-22_20 (341G in 3116s)
            [2026-12-22 18:07:07Z] Backup completed: 1 artifact(s), 5 bytes
            Backup completed: /share/other-db-2026-12-22_20 (1G in 1s)
            Backup completed: /share/../orders-db-x (1G in 1s)
            """;
        BackupRunProcessor.OutputNamesFromLog(log, "orders-db").Should().Equal("orders-db-2026-12-22_20-files.tar", "orders-db-2026-12-22_20");
        BackupRunProcessor.OutputNamesFromLog(null, "orders-db").Should().BeEmpty();
    }

    [Theory]
    [InlineData("a-1/base.tar", true)]
    [InlineData("a-1", true)]
    [InlineData("a-1.zst", true)]
    [InlineData("a-1.tar.zst", true)]
    [InlineData("a-1.tar.zst.backora-partial", true)]
    [InlineData("a-10.zst", false)]
    [InlineData("a-2/base.tar", false)]
    public void A_file_belongs_to_the_output_it_is_or_was_made_from(string path, bool expected) =>
        BackupRunProcessor.BelongsTo(path, ["a-1"]).Should().Be(expected);

    [Fact]
    public void Broken_connections_are_worth_another_attempt_and_bugs_are_not()
    {
        OffloadRunProcessor.IsNetworkError(new HttpRequestException("The SSL connection could not be established")).Should().BeTrue();
        OffloadRunProcessor.IsNetworkError(new InvalidOperationException("x", new IOException("reset"))).Should().BeTrue();
        OffloadRunProcessor.IsNetworkError(new NullReferenceException()).Should().BeFalse();
    }

    [Fact]
    public async Task A_missing_share_is_reported_and_a_plain_folder_is_not_taken_for_storage()
    {
        if (!CanRun) return;
        var dir = Directory.CreateTempSubdirectory("share-").FullName;
        try
        {
            (await BashAsync(WorkerShare.EnsureCommand("", dir))).Out.Should().StartWith("UNMOUNTED");
            (await BashAsync(WorkerShare.EnsureCommand("127.0.0.1:/nothing", dir))).Out.Should().StartWith("UNMOUNTED");
            (await BashAsync(WorkerShare.EnsureCommand("", "/proc"))).Out.Trim().Should().Be("MOUNTED");
            (await BashAsync($"{WorkerShare.StorageFunction}; on_storage '{dir}' && echo yes || echo no")).Out.Trim().Should().Be("no");
            (await BashAsync($"{WorkerShare.StorageFunction}; on_storage /nonexistent && echo yes || echo no")).Out.Trim().Should().Be("no");
            (await BashAsync($"{WorkerShare.StorageFunction}; on_storage /proc && echo yes || echo no")).Out.Trim().Should().Be("yes");
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task What_is_left_on_the_share_is_found_raw_or_compressed()
    {
        if (!CanRun) return;
        var share = Directory.CreateTempSubdirectory("share-").FullName;
        try
        {
            Directory.CreateDirectory($"{share}/db/db-1"); File.WriteAllText($"{share}/db/db-2.sql", "x");
            File.WriteAllText($"{share}/db/db-3.tar.zst", "x"); File.WriteAllText($"{share}/db/db-4.sql.zst", "x");
            var lines = (await BashAsync(WorkerShare.OutputsCommand(share + "/db", ["db-1", "db-2.sql", "db-3", "db-4.sql", "db-5", "it's"]))).Out.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            lines.Should().HaveCount(4);
            lines[0].Should().MatchRegex(@"^\d+\tdb-1$");
            lines[1..].Should().Equal("-\tdb-2.sql", "-\tdb-3", "-\tdb-4.sql");
        }
        finally { Directory.Delete(share, true); }
    }

    [Fact]
    public async Task Only_unfinished_files_of_the_copy_are_removed()
    {
        if (!CanRun) return;
        var dir = Directory.CreateTempSubdirectory("copy-").FullName;
        try
        {
            foreach (var f in new[] { "db.tar.zst", "db.tar.zst.a1b2c3d4.partial", "notes.partial" }) File.WriteAllText(Path.Combine(dir, f), "x");
            (await BashAsync(OffloadRunProcessor.PartialFilesCommand(dir))).Code.Should().Be(0);
            Directory.GetFiles(dir).Select(Path.GetFileName).Should().BeEquivalentTo(["db.tar.zst", "notes.partial"]);
            (await BashAsync(OffloadRunProcessor.PartialFilesCommand(dir + "-missing"))).Code.Should().Be(0);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(true, 2.0, 30.0)]   // 48 MiB, 32 MiB/s shared by two compressions: 16 MiB/s each (a second's head start)
    [InlineData(false, 0.0, 1.5)]
    public async Task Compressing_leaves_room_on_the_network_only_while_something_is_uploading(bool uploading, double atLeast, double atMost)
    {
        var dir = Directory.CreateTempSubdirectory("pace-").FullName;
        try
        {
            foreach (var (pid, name) in new[] { ("11", "zstd"), ("12", "zstd"), ("13", uploading ? "rclone" : "bash") })
            {
                Directory.CreateDirectory($"{dir}/proc/{pid}");
                await File.WriteAllTextAsync($"{dir}/proc/{pid}/comm", name + "\n");
            }
            await File.WriteAllTextAsync($"{dir}/hasher.py", ChecksumScripts.Hasher);
            await File.WriteAllBytesAsync($"{dir}/db.sql", new byte[48 << 20]);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var r = await BashAsync("BACKORA_PACE=32 BACKORA_PROC=./proc python3 ./hasher.py cat ./db.sql ./progress compress 50331648 0 | wc -c", dir);
            r.Out.Trim().Should().Be("50331648", "a slower read is still the whole file");
            clock.Elapsed.TotalSeconds.Should().BeInRange(atLeast, atMost);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task A_large_upload_reads_the_file_once_and_leaves_no_object_that_differs()
    {
        var dir = Directory.CreateTempSubdirectory("upload-").FullName;
        try
        {
            Directory.CreateDirectory($"{dir}/src/db-1"); Directory.CreateDirectory($"{dir}/dst/db-1"); Directory.CreateDirectory($"{dir}/w");
            var data = new byte[40 << 20]; Random.Shared.NextBytes(data);
            await File.WriteAllBytesAsync($"{dir}/src/db-1/base file.zst", data);
            await File.WriteAllTextAsync($"{dir}/src/notes.txt", "small");
            // Stands in for rclone, which stores whatever arrived even when it is less than the announced size.
            await File.WriteAllTextAsync($"{dir}/rclone", """
                #!/bin/bash
                echo "$1" >> ./calls
                case "$1" in
                  copy) while IFS= read -r f; do cp "$2/$f" "$3/$f"; done < "$5" ;;
                  md5sum) [ -f "$2.md5" ] && echo "$(cat "$2.md5")  x" ;;
                  deletefile) rm -f "$2" "$2.md5" ;;
                  rcat) cat > "$2"; printf '%s' "${7#md5chksum=}" | base64 -d | od -An -tx1 | tr -d ' \n' > "$2.md5" ;;
                esac
                """);
            File.SetUnixFileMode($"{dir}/rclone", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var md5 = System.Security.Cryptography.MD5.HashData(data);
            await File.WriteAllTextAsync($"{dir}/w/hasher.py", ChecksumScripts.Hasher);
            await File.WriteAllTextAsync($"{dir}/w/{TransferScripts.SmallFiles}", "notes.txt\n");
            await File.WriteAllTextAsync($"{dir}/w/{TransferScripts.LargeFiles}", $"{data.Length}\t{Convert.ToHexStringLower(md5)}\t{Convert.ToBase64String(md5)}\tdb-1/base file.zst\n");
            await File.WriteAllTextAsync($"{dir}/w/offload.sh", TransferScripts.UploadOnce($"{dir}/rclone", $"{dir}/src", $"{dir}/dst", "", data.Length + 5, 5));

            // One byte differs from what was verified: three tries, no object left, a failure.
            var good = data[^1]; data[^1] ^= 1;
            await File.WriteAllBytesAsync($"{dir}/src/db-1/base file.zst", data);
            var r = await BashAsync("bash ./offload.sh", $"{dir}/w");
            r.Code.Should().NotBe(0);
            r.Out.Should().Contain("is not the file that was verified").And.Contain("BKO_ERROR db-1/base file.zst");
            File.Exists($"{dir}/dst/db-1/base file.zst").Should().BeFalse();

            data[^1] = good;
            await File.WriteAllBytesAsync($"{dir}/src/db-1/base file.zst", data);
            r = await BashAsync("bash ./offload.sh", $"{dir}/w");
            r.Code.Should().Be(0, r.Out);
            (await File.ReadAllBytesAsync($"{dir}/dst/db-1/base file.zst")).AsSpan().SequenceEqual(data).Should().BeTrue();
            File.Exists($"{dir}/dst/notes.txt").Should().BeTrue();
            DetachedProcess.ParseProgress(await File.ReadAllTextAsync($"{dir}/w/progress")).Should().Be(new ProgressSample(data.Length + 5, data.Length + 5, "upload", true));

            // Tried again after everything went up: nothing is sent twice.
            File.Delete($"{dir}/w/calls");
            (await BashAsync("bash ./offload.sh", $"{dir}/w")).Code.Should().Be(0);
            (await File.ReadAllLinesAsync($"{dir}/w/calls")).Should().Equal("copy", "md5sum");
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task<(string Result, string Log)> ScanAsync(string job, string work, bool onlyOutputs, long? notBefore = null)
    {
        await File.WriteAllTextAsync(Path.Combine(work, "hasher.py"), ChecksumScripts.Hasher);
        await File.WriteAllTextAsync(Path.Combine(work, "scan.sh"), ChecksumScripts.BackupFiles(job, 60, compress: true, notBeforeEpoch: notBefore, onlyOutputs: onlyOutputs, compressSlots: 1));
        var r = await BashAsync("bash ./scan.sh", work);
        r.Code.Should().Be(0, r.Out);
        return (await File.ReadAllTextAsync(Path.Combine(work, "result")), await File.ReadAllTextAsync(Path.Combine(work, ChecksumScripts.CompressLog)));
    }

    [Fact]
    public async Task Checking_an_old_backup_again_takes_its_outputs_whatever_their_age_and_nothing_else()
    {
        if (!HasZstd) return;
        var job = Directory.CreateTempSubdirectory("job-").FullName;
        var work = Directory.CreateTempSubdirectory("backora-verify-").FullName;
        try
        {
            Directory.CreateDirectory($"{job}/db-1");
            File.WriteAllText($"{job}/db-1/base.tar", new string('a', 5000)); File.WriteAllText($"{job}/db-1/pg_wal.tar", "wal");
            File.WriteAllText($"{job}/db-2.sql", "the next backup");
            foreach (var f in Directory.GetFiles($"{job}/db-1")) File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-3));
            await File.WriteAllTextAsync(Path.Combine(work, "outputs.txt"), "db-1\n");

            var (result, log) = await ScanAsync(job, work, onlyOutputs: true);
            RemoteFiles.Parse(result).Select(f => f.RelativePath).Should().Equal("db-1.tar.zst");
            log.Should().Contain("COMPRESSED\tdb-1\tdb-1.tar.zst");
            Directory.Exists($"{job}/db-1").Should().BeFalse("only the compressed file stays");
            File.Exists($"{job}/db-2.sql").Should().BeTrue("another backup's files are not touched");

            // Again (the step restarted, or it was compressed but never uploaded): the compressed file is found.
            File.Delete(Path.Combine(work, "known.txt"));
            RemoteFiles.Parse((await ScanAsync(job, work, onlyOutputs: true)).Result).Select(f => f.RelativePath).Should().Equal("db-1.tar.zst");
        }
        finally { Directory.Delete(job, true); Directory.Delete(work, true); }
    }

    [Fact]
    public async Task An_output_that_shows_up_late_in_the_listing_is_waited_for()
    {
        if (!HasZstd) return;
        var job = Directory.CreateTempSubdirectory("job-").FullName;
        var work = Directory.CreateTempSubdirectory("backora-verify-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(work, "outputs.txt"), "db-1.sql\n");
            var scan = ScanAsync(job, work, onlyOutputs: false, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60);
            await Task.Delay(1500);
            await File.WriteAllTextAsync($"{job}/db-1.sql", "dump");
            RemoteFiles.Parse((await scan).Result).Select(f => f.RelativePath).Should().Equal("db-1.sql.zst");
        }
        finally { Directory.Delete(job, true); Directory.Delete(work, true); }
    }

    [Fact]
    public async Task Compressions_take_turns()
    {
        if (!HasZstd) return;
        var job = Directory.CreateTempSubdirectory("job-").FullName;
        var work = Directory.CreateTempSubdirectory("backora-verify-").FullName;
        try
        {
            File.WriteAllText($"{job}/db-1.sql", "dump");
            // Another compression holds the only slot for small backups for a while.
            using var other = Process.Start("/bin/bash", ["-c", "mkdir -p /var/tmp/backora-locks; exec 9>>/var/tmp/backora-locks/small-1; flock 9; sleep 4"]);
            await Task.Delay(500);
            var scan = ScanAsync(job, work, onlyOutputs: false);
            await Task.Delay(1500);
            (await File.ReadAllTextAsync(Path.Combine(work, "progress"))).Should().Contain("compress-wait");
            File.Exists($"{job}/db-1.sql").Should().BeTrue();
            RemoteFiles.Parse((await scan).Result).Select(f => f.RelativePath).Should().Equal("db-1.sql.zst");
        }
        finally { Directory.Delete(job, true); Directory.Delete(work, true); }
    }
}
