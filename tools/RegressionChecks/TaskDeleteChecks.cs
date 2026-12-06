using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using WTReplay.Core;
using WTReplay.Desktop;
using WTReplay.Infrastructure;

internal static class TaskDeleteChecks
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly Type Checkpoint = typeof(DownloadService).Assembly.GetType("WTReplay.Infrastructure.JobCheckpoint")!;
    private static string root = "";
    private static string worker = "";
    private static int count;

    private static async Task Main(string[] args)
    {
        root = Directory.CreateDirectory(Path.Combine(args[0], "run-" + Guid.NewGuid().ToString("N"))).FullName;
        worker = args[1];
        await CompletedDeletion();
        await LockedFilesAndRestart();
        await OwnershipChecks();
        await InterruptedDeletion();
        await PauseAndContinue();
        await ConcurrentControls();
        await PendingTransferChecks();
        await ActiveTransferAndRestart();
        DesktopChecks();
        Console.WriteLine($"All {count} task deletion and control checks passed. Fixtures: {root}");
    }

    private static async Task CompletedDeletion()
    {
        var f = Fixture("completed");
        var other = Enqueue(f, 99, DownloadStage.Paused, "{\"PauseRequested\":true}");
        var sentinels = new[] {
            Put(Work(f, other), "other.bin"), Put(f.Store, ".steam-staging/depot_236394/shared.bin"),
            Put(f.Store, "recordings/keep.wrpl"), Put(f.Store, "imported/client.bin") };
        f.Repo.UpsertClient(new InstalledClient { Id = "imported", Path = Path.GetDirectoryName(sentinels[3])! });
        foreach (var stage in new[] { DownloadStage.Failed, DownloadStage.Cancelled, DownloadStage.Queued, DownloadStage.Paused, DownloadStage.Uninstalled })
        {
            var job = Enqueue(f, 100 + (int)stage, stage);
            foreach (string part in new[] { "previous-client-old/save.bin", "metadata-236394-old/a", "transfer-236394-old/b", "removed-client/c", "client/.wtreplay-reuse.tmp" })
                Put(Work(f, job), part);
            string readOnly = Put(Work(f, job), "readonly.bin");
            File.SetAttributes(readOnly, FileAttributes.ReadOnly);
            await Delete(f, job);
            Check(Missing(f, job) && !Directory.Exists(Work(f, job)), $"{stage} removes all owned work, including backups and read-only files");
        }
        var empty = Enqueue(f, 130, DownloadStage.Failed);
        await Delete(f, empty);
        Check(Missing(f, empty), "An empty task can be deleted");
        var installed = Enqueue(f, 131, DownloadStage.Queued);
        string final = Install(f, installed);
        Put(final, "Replays/owned.wrpl");
        bool eventChecked = false;
        f.Service.JobChanged += job =>
        {
            if (job.Id == installed.Id && job.Stage == DownloadStage.Deleted)
            {
                Check(Missing(f, installed) && !Directory.Exists(final) && !Directory.Exists(Work(f, installed))
                    && f.Repo.GetClients().All(c => c.Path != final), "Deleted is emitted only after filesystem and database cleanup");
                eventChecked = true;
            }
        };
        await Delete(f, installed);
        Check(eventChecked && sentinels.All(File.Exists) && f.Repo.GetClients().Single().Id == "imported", "Owned installation is removed while unrelated clients, replays, staging and tasks survive");
        await f.Service.StopForExitAsync();
    }

    private static async Task LockedFilesAndRestart()
    {
        var f = Fixture("file-lock");
        var job = Enqueue(f, 200, DownloadStage.Failed);
        string locked = Put(Work(f, job), "locked.bin");
        string other = Put(Work(f, job), "removable.bin");
        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Delete(f, job);
            var failed = Saved(f, job);
            Check(failed.Stage == DownloadStage.DeleteFailed && failed.DeletionRequested && failed.DeletionRemainingPaths.Contains(Work(f, job))
                && failed.Message.Contains("locked.bin") && File.Exists(locked) && !File.Exists(other), "Partial deletion keeps the record, names the locked file and lists the remaining directory");
            await f.Service.ContinueAsync(job.Id);
            Check(Saved(f, job).Stage == DownloadStage.DeleteFailed, "Continue cannot restart a task awaiting deletion");
            await Throws(() => f.Service.PrepareAsync(new[] { job.Build }, f.Store), "Prepare cannot reinstall a task with unfinished deletion");
        }
        await Delete(f, job);
        Check(Missing(f, job) && !File.Exists(locked), "Deletion retry succeeds after releasing a file lock");
        await f.Service.StopForExitAsync();

        f = Fixture("database-failure");
        job = Enqueue(f, 201, DownloadStage.Failed);
        Put(Work(f, job), "file.bin");
        Sql(f.Repo, "CREATE TRIGGER simulate_failed_commit BEFORE DELETE ON jobs BEGIN SELECT RAISE(ABORT, 'fixture commit failure'); END");
        await Delete(f, job);
        Check(Saved(f, job).Stage == DownloadStage.DeleteFailed && !Directory.Exists(Work(f, job)), "A failed database deletion retains a retryable record after files are cleaned");
        Sql(f.Repo, "DROP TRIGGER simulate_failed_commit");
        await f.Service.StopForExitAsync();
        var reopened = new DownloadService(new LibraryRepository(f.Repo.DatabasePath));
        await reopened.ReconcileLocalAsync();
        await Runner(reopened);
        Check(Missing(f, job), "Restart completes a deletion whose files were already removed");
        await reopened.StopForExitAsync();
    }

    private static async Task OwnershipChecks()
    {
        var f = Fixture("ownership");
        var job = Enqueue(f, 300, DownloadStage.Failed);
        string outside = Put(f.Store, "keep/sentinel.bin");
        string work = Directory.CreateDirectory(Work(f, job)).FullName;
        string link = Path.Combine(work, "redirect");
        Junction(link, Path.GetDirectoryName(outside)!);
        await Delete(f, job);
        Check(Saved(f, job).Stage == DownloadStage.DeleteFailed && File.Exists(outside), "A nested junction blocks cleanup without traversing its target");
        Directory.Delete(link);
        await Delete(f, job);
        Check(Missing(f, job) && File.Exists(outside), "A junction failure is retryable after the link is removed");

        job = Enqueue(f, 301, DownloadStage.Queued);
        string final = Install(f, job);
        string markerPath = Path.Combine(final, ".wtreplay-install.json");
        string marker = File.ReadAllText(markerPath);
        File.WriteAllText(markerPath, marker.Replace(job.Id, Guid.NewGuid().ToString("N")));
        await Delete(f, job);
        Check(Saved(f, job).Stage == DownloadStage.DeleteFailed && File.Exists(Path.Combine(final, "win64/aces.exe")), "A mismatched install marker prevents installation deletion");
        File.WriteAllText(markerPath, marker);
        string registeredInside = Path.Combine(Work(f, job), "imported");
        Put(registeredInside, "keep.bin");
        f.Repo.UpsertClient(new InstalledClient { Id = "nested-import", Path = registeredInside });
        await Delete(f, job);
        Check(Saved(f, job).Stage == DownloadStage.DeleteFailed && Directory.Exists(final), "A registered imported client inside task work prevents cleanup");
        f.Repo.RemoveClient("nested-import");
        var nested = Enqueue(f with { Store = registeredInside }, 302, DownloadStage.Paused);
        await Delete(f, job);
        Check(Saved(f, job).Stage == DownloadStage.DeleteFailed && Directory.Exists(final), "Another task rooted inside the deletion area prevents cleanup");
        string relocated = Directory.CreateDirectory(Path.Combine(f.Store, "separate-library")).FullName;
        Sql(f.Repo, "UPDATE jobs SET storage_root=$root WHERE id=$id", ("$root", relocated), ("$id", nested.Id));
        await Delete(f, Saved(f, nested));
        if (!Missing(f, job)) await Delete(f, job);
        Check(Missing(f, job), "Ownership conflicts can be resolved and deletion retried");

        var running = Enqueue(f, 306, DownloadStage.Queued);
        string runningPath = Install(f, running);
        string runningExe = Path.Combine(runningPath, "win64/aces.exe");
        File.Copy(worker, runningExe, overwrite: true);
        using (var process = Process.Start(new ProcessStartInfo(runningExe) { UseShellExecute = false, CreateNoWindow = true })!)
        {
            try
            {
                await Delete(f, running);
                Check(Saved(f, running).Stage == DownloadStage.DeleteFailed && Directory.Exists(runningPath), "A running client blocks deletion of its installation");
            }
            finally { if (!process.HasExited) { process.Kill(); process.WaitForExit(); } }
        }
        await Delete(f, running);
        Check(Missing(f, running), "Deletion can retry after the client exits");

        job = Enqueue(f, 303, DownloadStage.Failed);
        var preview = await f.Service.PreviewTaskDeletionAsync(job.Id);
        await Throws(() => f.Service.DeleteAsync(job.Id, preview with { JobId = "wrong" }), "A preview for a different task is rejected");
        await Throws(() => f.Service.DeleteAsync(job.Id, preview with { StorageRoot = root }), "A preview for a different library is rejected");
        string alias = Path.Combine(root, "library-alias");
        Junction(alias, f.Store);
        var aliased = Enqueue(f with { Store = alias }, 304, DownloadStage.Failed);
        await Throws(() => f.Service.PreviewTaskDeletionAsync(aliased.Id), "A library reached through a junction is rejected");
        var invalid = Enqueue(f, 305, DownloadStage.Failed);
        var bad = invalid with { Id = "..\\escape" };
        Sql(f.Repo, "UPDATE jobs SET id=$id,data=$data WHERE id=$old", ("$id", bad.Id), ("$data", JsonSerializer.Serialize(bad)), ("$old", invalid.Id));
        await Throws(() => f.Service.PreviewTaskDeletionAsync(bad.Id), "An invalid task id cannot escape its work directory");
        await f.Service.StopForExitAsync();
    }

    private static async Task InterruptedDeletion()
    {
        var f = Fixture("restart-after-move");
        var job = Enqueue(f, 400, DownloadStage.Queued);
        string final = Install(f, job);
        Save(f, Saved(f, job) with { Stage = DownloadStage.Deleting }, ApprovedCheckpoint(f, job, "{\"DeletionRequested\":true,\"CancellationRequested\":true,\"UninstallPending\":true}"));
        Directory.CreateDirectory(Work(f, job));
        Directory.Move(final, Path.Combine(Work(f, job), "removed-client"));
        var reopened = new DownloadService(new LibraryRepository(f.Repo.DatabasePath));
        await reopened.ReconcileLocalAsync();
        await Runner(reopened);
        Check(Missing(f, job) && !Directory.Exists(Work(f, job)) && f.Repo.GetClients().Count == 0, "Restart after detaching an installation finishes cleanup and removes its registration");
        await reopened.StopForExitAsync();

        f = Fixture("restart-partial-cleanup");
        job = Enqueue(f, 401, DownloadStage.DeleteFailed, "{\"DeletionRequested\":true,\"CancellationRequested\":true}");
        Put(Work(f, job), "removed-client/last.bin");
        Save(f, job, ApprovedCheckpoint(f, job, "{\"DeletionRequested\":true,\"CancellationRequested\":true}"));
        await f.Service.ReconcileLocalAsync();
        await Runner(f.Service);
        Check(Missing(f, job), "Startup resumes a partially cleaned deletion");
        await f.Service.StopForExitAsync();
    }

    private static async Task PauseAndContinue()
    {
        var f = Fixture("pause");
        var first = Enqueue(f, 500, DownloadStage.Queued);
        var second = Enqueue(f, 501, DownloadStage.Queued);
        await f.Service.PauseAsync(first.Id);
        Check(Saved(f, first).PauseRequested && Saved(f, first).Stage == DownloadStage.Paused && !Saved(f, second).PauseRequested, "Pause persists per task without pausing another task");
        var reopened = new LibraryRepository(f.Repo.DatabasePath);
        Check(reopened.GetJobs().Single(j => j.Id == first.Id).PauseRequested, "Pause survives reopening the database");
        using (RunnerLock(f))
        {
            await f.Service.ContinueAsync(first.Id);
            await Runner(f.Service);
        }
        Check(!Saved(f, first).PauseRequested && Saved(f, first).Stage == DownloadStage.Queued, "Continue clears a persisted pause and queues recovery");
        var stale = InternalSaved(f, first);
        await f.Service.PauseAsync(first.Id);
        var checkpoint = CheckpointOf(stale);
        typeof(DownloadService).GetMethod("Save", Hidden)!.Invoke(f.Service, new object?[] { stale, DownloadStage.Preflight, "stale progress", checkpoint, null, null, null, null });
        Check(Saved(f, first).PauseRequested, "An old progress update cannot erase a newer pause request");
        stale = InternalSaved(f, first);
        typeof(DownloadService).GetMethod("Save", Hidden)!.Invoke(f.Service, new object?[] { stale, DownloadStage.Ready, "completed", CheckpointOf(stale), 1d, null, null, null });
        Check(!Saved(f, first).PauseRequested && new JobItem(Saved(f, first)).Stage == "已准备就绪", "A task that completes at the pause boundary clears its pending pause");
        await f.Service.StopForExitAsync();

        f = Fixture("legacy-migration");
        first = Enqueue(f, 502, DownloadStage.Queued, "{\"HistoryHidden\":true}");
        second = Enqueue(f, 503, DownloadStage.Cancelled, "{\"HistoryHidden\":true}");
        f.Repo.SetSetting("downloadQueuePaused", "1");
        await f.Service.ReconcileLocalAsync();
        Check(f.Repo.GetJobs().All(j => !j.HistoryHidden) && Saved(f, first).PauseRequested
            && !Saved(f, second).PauseRequested && f.Repo.GetSetting("downloadQueuePaused") == null, "Legacy hidden records reappear and global pause migrates to individual tasks");
        await f.Service.StopForExitAsync();
    }

    private static async Task ConcurrentControls()
    {
        var f = Fixture("concurrent");
        var job = Enqueue(f, 600, DownloadStage.Failed);
        string file = Put(Work(f, job), "keep-until-unlocked.bin");
        var preview = await f.Service.PreviewTaskDeletionAsync(job.Id);
        using (RunnerLock(f))
        {
            await f.Service.DeleteAsync(job.Id, preview);
            await Runner(f.Service);
            Check(Saved(f, job).Stage == DownloadStage.DeleteFailed && Saved(f, job).DeletionRemainingPaths.Contains(Work(f, job)) && File.Exists(file), "Another app instance holding the runner lock produces a retryable deletion failure");
            await Task.WhenAll(f.Service.DeleteAsync(job.Id, preview), f.Service.ContinueAsync(job.Id), f.Service.PauseAsync(job.Id));
            await Runner(f.Service);
            Check(Saved(f, job).DeletionRequested && !Saved(f, job).PauseRequested, "Pause and Continue cannot overwrite deletion intent");
        }
        var second = Enqueue(f, 601, DownloadStage.Failed);
        var secondPreview = await f.Service.PreviewTaskDeletionAsync(second.Id);
        await Task.WhenAll(f.Service.DeleteAsync(job.Id, preview), f.Service.DeleteAsync(job.Id, preview), f.Service.DeleteAsync(second.Id, secondPreview));
        await Runner(f.Service);
        Check(Missing(f, job) && Missing(f, second), "Repeated deletion and another task's deletion both complete");
        await f.Service.DeleteAsync(job.Id, preview);
        Check(Missing(f, job), "A repeated call after deletion is harmless");
        await f.Service.StopForExitAsync();
    }

    private static async Task PendingTransferChecks()
    {
        var f = Fixture("pending-offline");
        string exe = Put(Path.Combine(f.Store, "fake-steam"), "steam.exe");
        f.Repo.SetSetting("steamExePath", exe);
        string output = Path.Combine(Path.GetDirectoryName(exe)!, "steamapps/content/app_236390");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        Directory.CreateDirectory(Path.Combine(f.Store, ".steam-staging"));
        Junction(output, Path.Combine(f.Store, ".steam-staging"));

        var job = Enqueue(f, 700, DownloadStage.WaitingForSteam);
        Save(f, job, Pending(job, exe, sent: false));
        string shared = Put(f.Store, ".steam-staging/depot_236394/shared.bin");
        await Delete(f, job);
        Check(Saved(f, job).Stage == DownloadStage.DeleteFailed && File.Exists(shared) && Saved(f, job).HasPendingSteamTransfer, "An unsent command cannot claim existing shared staging");
        File.Delete(shared);
        Directory.Delete(Path.GetDirectoryName(shared)!);
        await Delete(f, job);
        Check(Missing(f, job), "An unsent transfer with empty staging can settle and delete");

        job = Enqueue(f, 701, DownloadStage.WaitingForSteam);
        Save(f, job, Pending(job, exe));
        string partial = Put(f.Store, ".steam-staging/depot_236394/partial.bin");
        await Delete(f, job);
        Check(Missing(f, job) && !File.Exists(partial), "A stopped Steam transfer with no filter is reclaimed and cleaned");

        job = Enqueue(f, 702, DownloadStage.WaitingForSteam);
        Save(f, job, Pending(job, exe, filter: "some-file.bin"));
        partial = Put(f.Store, ".steam-staging/depot_236394/preserved.bin");
        await Delete(f, job);
        Check(Saved(f, job).Stage == DownloadStage.DeleteFailed && Saved(f, job).HasPendingSteamTransfer && File.Exists(partial), "A stopped Steam process with an unrestored filter retains recovery records and files");
        Save(f, Saved(f, job), Pending(job, exe, deleting: true));

        var other = Enqueue(f, 703, DownloadStage.WaitingForSteam);
        Save(f, other, Pending(other, exe));
        await Delete(f, job);
        Check(Saved(f, job).Stage == DownloadStage.DeleteFailed && File.Exists(partial), "Two pending tasks claiming the same depot staging block deletion");
        Save(f, other, "{}");
        await Delete(f, job);

        job = Enqueue(f, 704, DownloadStage.WaitingForSteam);
        Save(f, job, Pending(job, Path.Combine(f.Store, "other/steam.exe")));
        await Delete(f, job);
        Check(Saved(f, job).Stage == DownloadStage.DeleteFailed && Saved(f, job).HasPendingSteamTransfer, "A task bound to another Steam installation retains recovery state");
        var local = Enqueue(f, 705, DownloadStage.Failed);
        await Delete(f, local);
        Check(Missing(f, local) && !Missing(f, job), "An unresolved transfer does not prevent deleting a separate local-only task");
        await f.Service.StopForExitAsync();
    }

    private static async Task ActiveTransferAndRestart()
    {
        var f = Fixture("active-transfer");
        string steamRoot = Directory.CreateDirectory(Path.Combine(f.Store, "fake-steam")).FullName;
        string exe = Path.Combine(steamRoot, "steam.exe");
        File.Copy(worker, exe);
        f.Repo.SetSetting("steamExePath", exe);
        string output = Path.Combine(steamRoot, "steamapps/content/app_236390");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        Directory.CreateDirectory(Path.Combine(f.Store, ".steam-staging"));
        Junction(output, Path.Combine(f.Store, ".steam-staging"));
        using var process = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            var job = Enqueue(f, 800, DownloadStage.Downloading);
            string log = Put(steamRoot, "logs/console_log.txt", Stamp("Downloading depot 236394"));
            string staged = Put(f.Store, ".steam-staging/depot_236394/active.bin");
            Save(f, job, Pending(job, exe, process: process));
            await f.Service.DeleteAsync(job.Id, await f.Service.PreviewTaskDeletionAsync(job.Id));
            await Task.Delay(400);
            Check(Saved(f, job).Stage == DownloadStage.Deleting && File.Exists(staged) && Saved(f, job).HasPendingSteamTransfer, "An active transfer retains files and pending recovery while deletion waits");
            await f.Service.StopForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Check(File.Exists(staged) && Saved(f, job).DeletionRequested, "Closing during transfer settlement preserves deletion intent and files");
            var resumed = new DownloadService(new LibraryRepository(f.Repo.DatabasePath));
            await resumed.ReconcileLocalAsync();
            await Task.Delay(200);
            File.AppendAllText(log, Stamp($"Depot download complete : \"{Path.Combine(output, "depot_236394")}\" (manifest {job.Build.ProgramManifest})"));
            await Runner(resumed);
            Check(Missing(f, job) && !Directory.Exists(Path.GetDirectoryName(staged)!), "Restart waits for the matching transfer completion then cleans its staging");
            await resumed.StopForExitAsync();

            var retryService = new DownloadService(f.Repo);
            var busy = Enqueue(f, 802, DownloadStage.Failed);
            string lockedPath = Put(Work(f, busy), "locked.bin");
            using (var locked = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var retryPreview = await retryService.PreviewTaskDeletionAsync(busy.Id);
                await retryService.DeleteAsync(busy.Id, retryPreview);
                await Runner(retryService);
                var transfer = Enqueue(f, 803, DownloadStage.Downloading);
                File.WriteAllText(log, Stamp("Downloading depot 236394"));
                Put(f.Store, ".steam-staging/depot_236394/next.bin");
                Save(f, transfer, Pending(transfer, exe, process: process));
                await retryService.DeleteAsync(transfer.Id, await retryService.PreviewTaskDeletionAsync(transfer.Id));
                await Task.Delay(400);
                Check(Saved(f, transfer).Stage == DownloadStage.Deleting && Saved(f, busy).Stage == DownloadStage.DeleteFailed, "A failed cleanup and an active transfer can coexist in the deletion queue");
                locked.Dispose();
                await retryService.DeleteAsync(busy.Id, retryPreview);
                File.AppendAllText(log, Stamp($"Depot download complete : \"{Path.Combine(output, "depot_236394")}\" (manifest {transfer.Build.ProgramManifest})"));
                await Runner(retryService);
                Check(Missing(f, busy) && Missing(f, transfer), "Retrying a failed deletion during another cleanup schedules a follow-up run");
            }
            await retryService.StopForExitAsync();

            var wrong = Enqueue(f, 801, DownloadStage.Downloading);
            File.WriteAllText(log, Stamp($"Depot download complete : \"{Path.Combine(f.Store, "unrelated/depot_236394")}\" (manifest {wrong.Build.ProgramManifest})"));
            staged = Put(f.Store, ".steam-staging/depot_236394/wrong-output.bin");
            Save(f, wrong, Pending(wrong, exe, process: process));
            var s = new DownloadService(f.Repo);
            await s.DeleteAsync(wrong.Id, await s.PreviewTaskDeletionAsync(wrong.Id));
            await Runner(s);
            Check(Saved(f, wrong).Stage == DownloadStage.DeleteFailed && File.Exists(staged), "A completion log for a different output path cannot authorize staging cleanup");
            await s.StopForExitAsync();
        }
        finally { if (!process.HasExited) { process.Kill(); process.WaitForExit(); } }
    }

    private static void DesktopChecks()
    {
        string? expectedRoot = Environment.GetEnvironmentVariable("WTREPLAY_PROJECT_ROOT");
        string? detectedRoot = (string?)typeof(MainViewModel).GetMethod("FindProjectRoot", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);
        Check(!string.IsNullOrEmpty(expectedRoot) && string.Equals(detectedRoot, expectedRoot, StringComparison.OrdinalIgnoreCase),
            "Project discovery uses build files after obsolete planning documents are removed");
        var f = Fixture("desktop");
        var job = Enqueue(f, 900, DownloadStage.Paused, "{\"PauseRequested\":true}");
        var hidden = Enqueue(f, 901, DownloadStage.Cancelled, "{\"HistoryHidden\":true}");
        using var model = new MainViewModel(action => action());
        typeof(MainViewModel).GetField("repository", Hidden)!.SetValue(model, f.Repo);
        void Refresh() => typeof(MainViewModel).GetMethod("RefreshJobs", Hidden)!.Invoke(model, null);
        Refresh();
        Check(model.VisibleJobs.Count == 2, "The task list includes legacy hidden records without a history switch");
        var item = model.VisibleJobs.Single(j => j.Id == job.Id);
        Check(item.CanRetry && !item.CanPause && item.CanDelete, "Paused rows expose Continue and Delete");
        int resets = 0;
        model.VisibleJobs.CollectionChanged += (_, e) => { if (e.Action == NotifyCollectionChangedAction.Reset) resets++; };
        for (int i = 0; i < 20; i++)
        {
            Save(f, job with { Stage = DownloadStage.Downloading, Progress = i / 20d }, "{}");
            Refresh();
        }
        Check(ReferenceEquals(item, model.VisibleJobs.Single(j => j.Id == job.Id)) && resets == 0 && item.CanPause, "Progress updates retain row controls and leave pause intent unchanged");
        Save(f, job with { Stage = DownloadStage.Deleting }, "{\"DeletionRequested\":true}");
        Refresh();
        Check(!item.CanRetry && !item.CanPause && !item.CanDelete && item.Stage == "正在删除", "Deleting rows disable conflicting controls");
        Save(f, job with { Stage = DownloadStage.DeleteFailed }, JsonSerializer.Serialize(new { DeletionRequested = true, DeletionRemainingPaths = new[] { Work(f, job) } }));
        Refresh();
        Check(item.CanDelete && !item.CanRetry && item.RemainingPaths.Contains(job.Id) && item.Stage == "删除未完成", "Deletion failures expose the remaining path and a Delete retry");
        var old = JsonSerializer.Deserialize<DownloadJob>("{\"Id\":\"old\",\"Stage\":7}")!;
        Check(new JobItem(old).Stage == "已暂停", "Existing persisted stage numbers retain their meaning");
    }

    private static string ApprovedCheckpoint(FixtureData fixture, DownloadJob job, string json)
    {
        var checkpoint = JsonNode.Parse(json)!.AsObject();
        var approval = typeof(DownloadService).GetMethod("CreateDeletionApproval", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, new[] { InternalSaved(fixture, job) });
        checkpoint["DeletionApproval"] = JsonSerializer.SerializeToNode(approval, approval!.GetType());
        return checkpoint.ToJsonString();
    }
    private sealed record FixtureData(LibraryRepository Repo, string Store, DownloadService Service);
    private static FixtureData Fixture(string name)
    {
        string dir = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        var repo = new LibraryRepository(Path.Combine(dir, "library.db"));
        repo.SetSetting("steamExePath", Path.Combine(dir, "absent/steam.exe"));
        return new(repo, Directory.CreateDirectory(Path.Combine(dir, "store")).FullName, new DownloadService(repo));
    }
    private static DownloadJob Enqueue(FixtureData f, int id, DownloadStage stage, string checkpoint = "{}")
    {
        var build = new BuildSpec { Id = id.ToString(), GameVersion = "2.57.1.126", ProgramManifest = (id * 10 + 1).ToString(), ResourceManifest = (id * 10 + 2).ToString() };
        var job = (DownloadJob)typeof(LibraryRepository).GetMethod("Enqueue", Hidden)!.Invoke(f.Repo, new object[] { build, f.Store })!;
        Save(f, job with { Stage = stage }, checkpoint);
        return Saved(f, job);
    }
    private static void Save(FixtureData f, DownloadJob job, string checkpoint, InstalledClient? client = null) =>
        typeof(LibraryRepository).GetMethod("SaveJob", Hidden)!.Invoke(f.Repo, new object?[] { job, JsonSerializer.Deserialize(checkpoint, Checkpoint), client });
    private static DownloadJob Saved(FixtureData f, DownloadJob job) => f.Repo.GetJobs().Single(j => j.Id == job.Id);
    private static bool Missing(FixtureData f, DownloadJob job) => f.Repo.GetJobs().All(j => j.Id != job.Id);
    private static object InternalSaved(FixtureData f, DownloadJob job) => typeof(LibraryRepository).GetMethod("GetSavedJob", Hidden)!.Invoke(f.Repo, new object[] { job.Id })!;
    private static object CheckpointOf(object saved) => saved.GetType().GetProperty("Checkpoint")!.GetValue(saved)!;
    private static string Work(FixtureData f, DownloadJob job) => Path.Combine(job.StorageRoot, ".downloads", job.Id);
    private static string Put(string dir, string path, string text = "fixture")
    {
        string target = Path.GetFullPath(path, dir);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, text);
        return target;
    }
    private static string Install(FixtureData f, DownloadJob job)
    {
        string final = Path.Combine(f.Store, "steam-" + job.Build.Id + "-full");
        Put(final, ".wtreplay-install.json", JsonSerializer.Serialize(new { Job = job.Id, Build = job.Build.Id, Program = job.Build.ProgramManifest, Resource = job.Build.ResourceManifest }));
        string exe = Put(final, "win64/aces.exe");
        Save(f, job with { Stage = DownloadStage.Ready, Directory = final }, "{}", new InstalledClient { Id = "steam-" + job.Build.Id, Path = final, ExecutablePath = exe });
        return final;
    }
    private static string Pending(DownloadJob job, string exe, bool sent = true, string? filter = null, Process? process = null, bool deleting = false) => JsonSerializer.Serialize(new
    {
        DeletionRequested = deleting, CancellationRequested = deleting,
        Pending = new { Depot = 236394, Manifest = job.Build.ProgramManifest, MetadataOnly = false, Log = new { Offset = 0, Identity = "" },
            SentAt = DateTimeOffset.Now.AddMinutes(-1), Sent = sent, Filter = filter, TransferId = Guid.NewGuid().ToString("N"), SteamExePath = exe,
            Session = process is null ? null : new { ProcessId = process.Id, StartedUtcTicks = process.StartTime.ToUniversalTime().Ticks } }
    });
    private static string Stamp(string text) => $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {text}\n";
    private static FileStream RunnerLock(FixtureData f) => new(f.Repo.DatabasePath + ".downloads.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    private static Task Runner(DownloadService svc) => ((Task)typeof(DownloadService).GetField("runner", Hidden)!.GetValue(svc)!).WaitAsync(TimeSpan.FromSeconds(15));
    private static async Task Delete(FixtureData f, DownloadJob job)
    {
        await f.Service.DeleteAsync(job.Id, await f.Service.PreviewTaskDeletionAsync(job.Id));
        await Runner(f.Service);
    }
    private static void Sql(LibraryRepository repo, string sql, params (string Name, string Value)[] values)
    {
        using var connection = new SqliteConnection("Data Source=" + repo.DatabasePath);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var value in values) command.Parameters.AddWithValue(value.Name, value.Value);
        command.ExecuteNonQuery();
    }
    private static void Junction(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/d /v:off /c mklink /J \"{link}\" \"{target}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        process.WaitForExit();
        if (process.ExitCode != 0) throw new IOException(process.StandardOutput.ReadToEnd());
    }
    private static async Task Throws(Func<Task> action, string message)
    {
        try { await action(); }
        catch (Exception error) when (error is IOException or InvalidDataException) { Check(true, message); return; }
        throw new Exception(message);
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + ++count + " " + message);
    }
}
