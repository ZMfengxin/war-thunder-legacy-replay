using System.Reflection;
using System.Text.Json;
using WTReplay.Core;
using WTReplay.Infrastructure;

internal static partial class HistoryMaintenanceSelfTests
{
    private static async Task CheckDeletionConfirmations(string fixture)
    {
        string root = Directory.CreateDirectory(Path.Combine(fixture, "deletion-confirmation")).FullName;
        var repository = new LibraryRepository(Path.Combine(root, "library.db"));
        repository.SetSetting("steamExePath", Path.Combine(root, "absent", "steam.exe"));
        var downloads = new DownloadService(repository);
        string store = Directory.CreateDirectory(Path.Combine(root, "store")).FullName;
        var build = new BuildSpec { Id = "4001", GameVersion = "2.55.0.7",
            ProgramManifest = "5001", ResourceManifest = "6001" };

        DownloadJob Add(string id, string profile = "full")
        {
            var job = repository.Enqueue(build with { Id = id }, store) with { Stage = DownloadStage.Paused };
            job = job with { Build = job.Build with { Profile = profile } };
            repository.SaveJob(job, new JobCheckpoint { PauseRequested = true });
            Directory.CreateDirectory(Work(job));
            File.WriteAllText(Path.Combine(Work(job), "keep-until-confirmed.bin"), "fixture");
            return job;
        }

        string Work(DownloadJob job) => Path.Combine(store, ".downloads", job.Id);

        string Install(DownloadJob job)
        {
            string final = Directory.CreateDirectory(Path.Combine(store, $"steam-{job.Build.Id}-{job.Build.Profile}")).FullName;
            File.WriteAllText(Path.Combine(final, ".wtreplay-install.json"), JsonSerializer.Serialize(new
            {
                Job = job.Id, Build = job.Build.Id, Program = job.Build.ProgramManifest, Resource = job.Build.ResourceManifest
            }));
            File.WriteAllText(Path.Combine(final, "client.bin"), "fixture");
            repository.UpsertClient(new InstalledClient { Id = job.Id, Path = final });
            return final;
        }

        async Task Reject(DownloadJob job, TaskDeletionPreview preview)
        {
            try
            {
                await downloads.DeleteAsync(job.Id, preview);
                throw new InvalidOperationException("A stale deletion confirmation was accepted.");
            }
            catch (TaskDeletionChangedException) { }
            Check(!repository.GetSavedJob(job.Id)!.Checkpoint.DeletionRequested && Directory.Exists(Work(job)),
                "Rejecting a stale confirmation changed the deletion intent or removed files.");
        }

        var retired = Add("4001", "minimal");
        var complete = Add("4002");
        string retiredInstall = Install(retired);
        string completeInstall = Install(complete);
        await downloads.DeleteAsync(complete.Id, await downloads.PreviewTaskDeletionAsync(complete.Id));
        await WaitForDeletionRunner(downloads);
        Check(repository.GetSavedJob(complete.Id) is null && !Directory.Exists(completeInstall)
            && Directory.Exists(retiredInstall), "An old-format task blocked a separate complete-install deletion.");
        await downloads.DeleteAsync(retired.Id, await downloads.PreviewTaskDeletionAsync(retired.Id));
        await WaitForDeletionRunner(downloads);
        Check(repository.GetSavedJob(retired.Id) is null && !Directory.Exists(retiredInstall)
            && repository.GetClients().Count == 0, "A retired installation could not be cleaned through the normal entry point.");

        var changing = Add("4003");
        var beforeTransfer = await downloads.PreviewTaskDeletionAsync(changing.Id);
        var pending = new PendingDepot(236391, changing.Build.ResourceManifest, false, new LogPosition(0, ""),
            DateTimeOffset.UtcNow, true, null, TransferId: Guid.NewGuid().ToString("N"));
        repository.SaveJob(changing, new JobCheckpoint { Pending = pending });
        await Reject(changing, beforeTransfer);

        var beforeReplacement = await downloads.PreviewTaskDeletionAsync(changing.Id);
        pending = pending with { TransferId = Guid.NewGuid().ToString("N") };
        repository.SaveJob(changing, new JobCheckpoint { Pending = pending });
        await Reject(changing, beforeReplacement);
        var current = await downloads.PreviewTaskDeletionAsync(changing.Id);
        await Reject(changing, current with { Paths = [store] });

        repository.SaveJob(changing, new JobCheckpoint());
        var beforeProgress = await downloads.PreviewTaskDeletionAsync(changing.Id);
        repository.SaveJob(changing with { Stage = DownloadStage.Downloading, Progress = 0.75 }, new JobCheckpoint());
        await Task.WhenAll(downloads.DeleteAsync(changing.Id, beforeProgress), downloads.DeleteAsync(changing.Id, beforeProgress));
        await WaitForDeletionRunner(downloads);
        Check(repository.GetSavedJob(changing.Id) is null && !Directory.Exists(Work(changing)),
            "Normal progress or a repeated confirmation prevented a valid deletion.");

        var interrupted = Add("4004");
        using (var locked = new FileStream(Path.Combine(Work(interrupted), "keep-until-confirmed.bin"),
            FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await downloads.DeleteAsync(interrupted.Id, await downloads.PreviewTaskDeletionAsync(interrupted.Id));
            await WaitForDeletionRunner(downloads);
            Check(repository.GetSavedJob(interrupted.Id) is { Job.Stage: DownloadStage.DeleteFailed,
                    Checkpoint.DeletionApproval: not null },
                "A partial cleanup lost the confirmed deletion scope.");
        }
        await downloads.StopForExitAsync();
        downloads = new DownloadService(new LibraryRepository(repository.DatabasePath));
        await downloads.ReconcileLocalAsync();
        await WaitForDeletionRunner(downloads);
        Check(repository.GetSavedJob(interrupted.Id) is null, "Restart did not finish cleanup within the saved scope.");

        var changedAfterApproval = Add("4005");
        using (new FileStream(repository.DatabasePath + ".downloads.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            await downloads.DeleteAsync(changedAfterApproval.Id, await downloads.PreviewTaskDeletionAsync(changedAfterApproval.Id));
            await WaitForDeletionRunner(downloads);
        }
        var saved = repository.GetSavedJob(changedAfterApproval.Id)!;
        repository.SaveJob(saved.Job with { Build = saved.Job.Build with { ResourceManifest = "9999" } }, saved.Checkpoint);
        await downloads.ReconcileLocalAsync();
        await WaitForDeletionRunner(downloads);
        Check(repository.GetSavedJob(changedAfterApproval.Id) is { Job.Stage: DownloadStage.DeleteFailed }
            && Directory.Exists(Work(changedAfterApproval)), "A changed build was deleted using an earlier approval.");
        await downloads.DeleteAsync(changedAfterApproval.Id, await downloads.PreviewTaskDeletionAsync(changedAfterApproval.Id));
        await WaitForDeletionRunner(downloads);
        Check(repository.GetSavedJob(changedAfterApproval.Id) is null, "An updated confirmation could not complete cleanup.");

        var oldIntent = Add("4006");
        repository.SaveJob(oldIntent with { Stage = DownloadStage.Deleting },
            new JobCheckpoint { DeletionRequested = true, CancellationRequested = true });
        await downloads.ReconcileLocalAsync();
        await WaitForDeletionRunner(downloads);
        Check(repository.GetSavedJob(oldIntent.Id) is { Job.Stage: DownloadStage.DeleteFailed }
            && Directory.Exists(Work(oldIntent)), "An old deletion intent with no saved scope removed files automatically.");
        await downloads.DeleteAsync(oldIntent.Id, await downloads.PreviewTaskDeletionAsync(oldIntent.Id));
        await WaitForDeletionRunner(downloads);
        Check(repository.GetSavedJob(oldIntent.Id) is null, "An old deletion intent could not be confirmed again.");
        await downloads.StopForExitAsync();
        Console.WriteLine("PASS retired-install cleanup, confirmation changes, duplicate clicks, partial cleanup and persisted approval");
    }

    private static Task WaitForDeletionRunner(DownloadService service) =>
        ((Task)typeof(DownloadService).GetField("runner", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(service)!).WaitAsync(TimeSpan.FromSeconds(10));
}
