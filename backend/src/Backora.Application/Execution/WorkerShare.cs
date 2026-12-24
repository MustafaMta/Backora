using Backora.Application.Abstractions;
using Backora.Domain;
using Backora.Domain.Execution;

namespace Backora.Application.Execution;

/// <summary>The staging share isn't mounted on the execution host: the operation waits for it instead of failing.</summary>
public sealed class ShareNotMountedException(string message) : RemoteOperationException(FailureClass.Connectivity, message);

/// <summary>
/// The staging share (and folder storage sites) are network mounts on the execution host. After a reboot a mount can be
/// missing while its empty mount point is still there: everything then "works" on the host's own disk. Finished backups
/// looked like "no files" and stayed on the share without an upload, and DR copies filled the host's disk. So the mount
/// is checked before the share is used, the staging share is mounted again when it is missing (its export is known from
/// Settings, as the templates do on the database servers), and a folder site that isn't mounted is refused.
/// </summary>
public static class WorkerShare
{
    /// <summary>Shell function <c>on_network PATH</c>: PATH is a mount point, or lies on a network file system.</summary>
    public const string MountedFunction =
        "on_network() { mountpoint -q -- \"$1\" 2>/dev/null && return 0; " +
        "case \"$(findmnt -n -o FSTYPE --target \"$1\" 2>/dev/null | tail -n 1)\" in nfs*|cifs|smb*|ceph*|fuse*|gluster*|9p) return 0 ;; esac; return 1; }";

    /// <summary>
    /// Shell function <c>on_storage PATH</c>, for folder sites: a mount of its own, a network file system, or a folder on
    /// another disk — anything but the execution host's own system disk (/, /var, /home...).
    /// </summary>
    public const string StorageFunction = MountedFunction +
        "; on_storage() { on_network \"$1\" && return 0; case \"$(findmnt -n -o TARGET --target \"$1\" 2>/dev/null | tail -n 1)\" in ''|/|/var|/var/*|/home|/tmp|/usr|/opt|/root|/boot|/boot/*|/run|/run/*) return 1 ;; esac; return 0; }";

    /// <summary>Prints MOUNTED, REMOUNTED or "UNMOUNTED reason" for the staging share, mounting it when it is missing.</summary>
    public static string EnsureCommand(string export, string path) =>
        MountedFunction + $"; p={ShellQuote.Quote(path)}; src={ShellQuote.Quote(export)}; " +
        "if on_network \"$p\"; then echo MOUNTED; exit 0; fi; " +
        "case \"$src\" in *:/*) ;; *) echo \"UNMOUNTED no NFS export is configured under Settings\"; exit 0 ;; esac; " +
        "mkdir -p -- \"$p\" 2>/dev/null; out=$(timeout 60 mount -t nfs \"$src\" \"$p\" 2>&1); " +
        "if on_network \"$p\"; then echo REMOUNTED; else echo \"UNMOUNTED $(printf '%s' \"${out:-mount failed}\" | tr '\\n' ' ')\"; fi";

    /// <summary>True when the share had to be mounted again. Throws (transient: the operation waits and retries) when it can't be.</summary>
    public static async Task<bool> EnsureStagingAsync(IRemoteSession worker, ExecutionEnvironment env, CancellationToken ct)
    {
        var r = await worker.RunAsync(EnsureCommand(env.NfsHost, env.NfsPath), TimeSpan.FromSeconds(90), ct);
        var state = r.StdOut.Trim();
        if (state.StartsWith("MOUNTED", StringComparison.Ordinal)) return false;
        if (state.StartsWith("REMOUNTED", StringComparison.Ordinal)) return true;
        var why = state.StartsWith("UNMOUNTED ", StringComparison.Ordinal) ? state[10..].Trim() : r.StdErr.Trim();
        throw new ShareNotMountedException(
            $"The backup share {env.NfsHost} isn't mounted on {env.NfsPath} on the execution host, and mounting it failed: {why}");
    }

    /// <summary>Prints "EPOCH TAB output" for a folder (when its list of files last changed), "- TAB output" for a file or an output already compressed.</summary>
    public static string OutputsCommand(string jobDirectory, IEnumerable<string> outputs) =>
        $"cd {ShellQuote.Quote(jobDirectory)} 2>/dev/null || exit 0; for o in {string.Join(' ', outputs.Select(ShellQuote.Quote))}; do " +
        "if [ -d \"./$o\" ]; then printf '%s\\t%s\\n' \"$(stat -c %Y \"./$o\")\" \"$o\"; " +
        "elif [ -e \"./$o\" ] || [ -e \"./$o.zst\" ] || [ -e \"./$o.tar.zst\" ]; then printf -- '-\\t%s\\n' \"$o\"; fi; done";

    /// <summary>Whether a folder site's folder is really on its storage, not on the execution host's own disk.</summary>
    public static async Task<bool> IsStorageAsync(IRemoteSession worker, string path, CancellationToken ct) =>
        (await worker.RunAsync($"{StorageFunction}; on_storage {ShellQuote.Quote(path)} && echo yes || echo no", TimeSpan.FromSeconds(30), ct))
            .StdOut.Trim() == "yes";

    public static async Task<bool> IsMountedAsync(IRemoteSession worker, string path, CancellationToken ct) =>
        (await worker.RunAsync($"{MountedFunction}; on_network {ShellQuote.Quote(path)} && echo yes || echo no", TimeSpan.FromSeconds(30), ct))
            .StdOut.Trim() == "yes";

    public static string NotMounted(string path) =>
        $"{path} isn't mounted on the execution host, so files would land on (or be looked for on) the host's own disk. Mount the storage there again, then retry.";
}
