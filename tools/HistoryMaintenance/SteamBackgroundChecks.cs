using System.Diagnostics;
using System.Text;
using WTReplay.Core;
using WTReplay.Infrastructure;

internal static partial class HistoryMaintenanceSelfTests
{
    private static async Task CheckBackgroundVerification(string fixture, BuildSpec build, byte[] yup)
    {
        CheckDesktopBridge();
        string root = Directory.CreateDirectory(Path.Combine(fixture, "background")).FullName;
        string cache = Directory.CreateDirectory(Path.Combine(root, "steam", "depotcache")).FullName;
        string package = Directory.CreateDirectory(Path.Combine(root, "yup", build.Id)).FullName;
        File.WriteAllBytes(Path.Combine(package, "warthunder.yup"), yup);
        byte[] program = CreateSteamManifest(236394, ulong.Parse(build.ProgramManifest),
            [FixtureFile.Create("warthunder.yup", yup)]);
        byte[] resource = CreateSteamManifest(236391, ulong.Parse(build.ResourceManifest),
            [FixtureFile.Create("content/base.bin", [1])]);
        string programPath = Path.Combine(cache, $"236394_{build.ProgramManifest}.manifest");
        string resourcePath = Path.Combine(cache, $"236391_{build.ResourceManifest}.manifest");
        File.WriteAllBytes(programPath, program);
        File.WriteAllBytes(resourcePath, resource);
        var desktop = new SteamDesktopMetadataSource(new DownloadService(
            new LibraryRepository(Path.Combine(root, "desktop-cache.db"))), root);
        Check(await desktop.ReadVersionAsync(build, default) == build.GameVersion,
            "The desktop metadata source did not reuse its complete offline cache.");
        int logins = 0;
        await using (var source = new SteamBackgroundMetadataSource(root, new InlineProgress<SteamBackgroundLogin>(_ => logins++)))
        {
            Check(await source.ReadVersionAsync(build, default) == build.GameVersion && logins == 0,
                "A fully verified cache required a Steam connection or ignored program-depot YUP.");
            // Exercise manifests written by SteamKit, which the pre-existing generator also consumes.
            SteamKit2.DepotManifest.Deserialize(program).SaveToFile(programPath);
            Check(await source.ReadVersionAsync(build, default) == build.GameVersion,
                "SteamKit serialized manifests were incompatible with the existing generator.");
            File.WriteAllBytes(programPath, CreateSteamManifest(236394, ulong.Parse(build.ProgramManifest),
                [FixtureFile.Create("win64/aces.exe", [1])]));
            File.WriteAllBytes(resourcePath, CreateSteamManifest(236391, ulong.Parse(build.ResourceManifest),
                [FixtureFile.Create("warthunder.yup", yup)]));
            Check(await source.ReadVersionAsync(build, default) == build.GameVersion && logins == 0,
                "A resource-depot YUP could not be read from the verified cache.");
            Check(await desktop.ReadVersionAsync(build, default) == build.GameVersion,
                "The desktop metadata source did not accept a resource-depot YUP.");
            File.WriteAllBytes(resourcePath, resource);
            try
            {
                _ = await source.ReadVersionAsync(build, default);
                throw new Exception("A build missing YUP in both depots was accepted.");
            }
            catch (NoVersionMetadataException) { }
        }
        try
        {
            _ = WTReplay.Infrastructure.DepotManifest.Parse(program, 236394, ulong.Parse(build.ProgramManifest) + 1);
            throw new Exception("A manifest was accepted for a different Build manifest ID.");
        }
        catch (InvalidDataException) { }
        var expected = new DepotFile("warthunder.yup", yup.Length, System.Security.Cryptography.SHA1.HashData(yup));
        File.WriteAllBytes(Path.Combine(package, "warthunder.yup"), new byte[yup.Length]);
        Check(!await expected.MatchesAsync(package, default), "A corrupt cached YUP passed SHA-1 verification.");
        Console.WriteLine("PASS background cache, both YUP depots, exact manifest IDs and SHA-1 binding");

        var candidates = Enumerable.Range(1, 15).Select(index => new HistoricalBuildCandidate
        {
            BuildId = (1000 + index).ToString(),
            ProgramManifest = (2000 + index).ToString(),
            ResourceManifest = (3000 + index).ToString(),
            RecordedOn = new DateOnly(2026, 1, index),
            SourceEvidence = "regression"
        }).ToArray();
        int active = 0, peak = 0;
        var countGate = new object();
        var updates = new List<int>();
        var fake = new TestMetadataSource(async (item, token) =>
        {
            int count = Interlocked.Increment(ref active);
            lock (countGate) peak = Math.Max(peak, count);
            try
            {
                await Task.Delay(15, token);
                return item.Id switch
                {
                    "1002" => throw new SteamBuildRejectedException("Manifest unavailable"),
                    "1003" => throw new NoVersionMetadataException("YUP missing"),
                    "1004" => throw new InvalidDataException("YUP checksum mismatch"),
                    _ => "2.0.0.1"
                };
            }
            finally { Interlocked.Decrement(ref active); }
        });
        string catalog = Path.Combine(root, "batch.json");
        var result = await HistoricalBuildVerifier.VerifyAsync(catalog, candidates, fake, default,
            new InlineProgress<HistoricalBuildVerificationProgress>(update => updates.Add(update.Completed)));
        Check(result.Count == 15 && peak is > 1 and <= 3 && updates.SequenceEqual(updates.Order()),
            "Background verification lost results, exceeded concurrency or reported backward progress.");
        var persisted = HistoricalBuildCatalog.Load(catalog);
        Check(persisted.Count == 15 && persisted.Count(item => item.Status == HistoricalBuildResolutionStatus.Verified) == 12
            && persisted.Single(item => item.BuildId == "1002").Status == HistoricalBuildResolutionStatus.SteamRejected
            && persisted.Single(item => item.BuildId == "1003").Status == HistoricalBuildResolutionStatus.NoVersionMetadata
            && persisted.Single(item => item.BuildId == "1004").Status == HistoricalBuildResolutionStatus.RetryableFailure,
            "Concurrent results were not persisted or errors were misclassified.");
        Console.WriteLine("PASS bounded concurrency, monotonic progress and serialized result persistence");

        foreach (string message in new[] { "登录验证失败", "网络断开" })
        {
            int requests = 0;
            var failedSource = new TestMetadataSource((_, _) =>
            {
                Interlocked.Increment(ref requests);
                return Task.FromException<string>(new SteamBackgroundUnavailableException(message));
            });
            string failedPath = Path.Combine(root, Guid.NewGuid() + ".json");
            try
            {
                await HistoricalBuildVerifier.VerifyAsync(failedPath, candidates, failedSource, default, null);
                throw new Exception("A failed session did not stop the batch.");
            }
            catch (SteamBackgroundUnavailableException error)
            {
                Check(requests <= 3 && !File.Exists(failedPath) && error.Message == message,
                    "A session failure continued through the Build list or marked unprocessed versions as failed.");
            }
        }
        using (var cancel = new CancellationTokenSource())
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var waiting = new TestMetadataSource(async (_, token) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                return "2.0.0.1";
            });
            string cancelledPath = Path.Combine(root, "cancelled.json");
            var verification = HistoricalBuildVerifier.VerifyAsync(cancelledPath, candidates, waiting, cancel.Token, null);
            await entered.Task;
            var timer = Stopwatch.StartNew();
            cancel.Cancel();
            var cancelled = await verification.WaitAsync(TimeSpan.FromSeconds(2));
            Check(cancelled.Count == 0 && !File.Exists(cancelledPath), "Cancellation marked unfinished versions as failed.");
            Console.WriteLine($"PASS cancellation in {timer.ElapsedMilliseconds} ms without failed-version pollution");
        }
        Console.WriteLine("PASS authentication and disconnect failures stop the batch");

        var firstSaved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string interruptedPath = Path.Combine(root, "interrupted.json");
        var interruptedSource = new TestMetadataSource(async (item, token) =>
        {
            if (item.Id == "1001") return "2.0.0.1";
            await firstSaved.Task.WaitAsync(token);
            throw new SteamBackgroundUnavailableException("connection lost after a saved result");
        });
        try
        {
            await HistoricalBuildVerifier.VerifyAsync(interruptedPath, candidates, interruptedSource, default,
                new InlineProgress<HistoricalBuildVerificationProgress>(update =>
                {
                    if (update.Completed == 1) firstSaved.TrySetResult();
                }));
            throw new Exception("A disconnected batch did not report interruption.");
        }
        catch (SteamBackgroundUnavailableException)
        {
            var saved = HistoricalBuildCatalog.Load(interruptedPath);
            Check(saved.Count == 1 && saved[0].BuildId == "1001"
                && saved[0].Status == HistoricalBuildResolutionStatus.Verified,
                "Disconnection lost a completed result or persisted an unprocessed failure.");
        }
        Console.WriteLine("PASS completed results survive a later disconnection");

        active = peak = 0;
        var sequential = await HistoricalBuildVerifier.VerifyAsync(Path.Combine(root, "desktop-sequential.json"),
            candidates, fake, default, null, maximumConcurrency: 1);
        Check(sequential.Count == candidates.Length && peak == 1,
            "Desktop verification used the global Steam filter concurrently.");
        Console.WriteLine("PASS desktop verification uses one global filter at a time");

        if (OperatingSystem.IsWindows())
        {
            string accountPath = Path.Combine(root, "test-account.dpapi");
            var account = new SteamBackgroundAccount("fixture-user", "fixture-refresh-token");
            account.Save(accountPath);
            Check(SteamBackgroundAccount.Read(accountPath) == account
                && !Encoding.UTF8.GetString(File.ReadAllBytes(accountPath)).Contains("fixture-refresh-token"),
                "Steam authorization was not encrypted or could not be reopened by the same Windows user.");
            File.WriteAllText(accountPath, "corrupt");
            Check(SteamBackgroundAccount.Read(accountPath) is null, "Corrupt authorization did not request login again.");
            Console.WriteLine("PASS encrypted authorization persistence and corrupt-token recovery");
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    private static void CheckDesktopBridge()
    {
        Check(SteamClientBridge.FormatCommand([SteamConsole.FilterCommand]) == "sDepotDownloadFileFilter"
            && SteamClientBridge.FormatCommand([SteamConsole.FilterCommand, ""]) == "sDepotDownloadFileFilter \"\""
            && SteamClientBridge.FormatCommand([SteamConsole.FilterCommand, "win64/a.bin;content/b.bin"])
                == "sDepotDownloadFileFilter \"win64/a.bin;content/b.bin\""
            && SteamClientBridge.FormatCommand(["+download_depot", "236390", "236394", "123", "456"])
                == "download_depot 236390 236394 123 456", "Steam console command arguments changed.");
        foreach (string[] invalid in new[]
        {
            new[] { SteamConsole.FilterCommand, "a\";quit" },
            new[] { SteamConsole.FilterCommand, "a\nquit" },
            new[] { "+download_depot", "236390", "236394", "123;quit" },
            new[] { "+download_depot", "1", "236394", "123" }
        })
        {
            try { _ = SteamClientBridge.FormatCommand(invalid); throw new Exception("Unsafe Steam command accepted."); }
            catch (IOException) { }
        }
        using var local = System.Text.Json.JsonDocument.Parse("""[{"title":"SharedJSContext","type":"page","webSocketDebuggerUrl":"ws://127.0.0.1:8080/devtools/page/abc"}]""");
        Check(SteamClientBridge.FindSharedContext(local.RootElement).IsLoopback, "Steam context was not loopback.");
        using var remote = System.Text.Json.JsonDocument.Parse("""[{"title":"SharedJSContext","type":"page","webSocketDebuggerUrl":"ws://example.com:8080/devtools/page/abc"}]""");
        try { _ = SteamClientBridge.FindSharedContext(remote.RootElement); throw new Exception("Remote context accepted."); }
        catch (SteamBackgroundUnavailableException) { }

        const string reply = "\"sDepotDownloadFileFilter\" = \"a.bin;b.bin\"";
        Check(SteamConsole.ObserveFilterQuery([reply], "steam.exe", directCommand: true) == "a.bin;b.bin"
            && SteamConsole.ObserveFilterQuery([reply], "steam.exe") is null,
            "A direct filter reply was lost or legacy command attribution changed.");
        string[] disconnected = ["Downloading depot 236394 (1 files, 1024 bytes) ...", "Depot download failed : Failed downloading 1 manifests (No connection)"];
        Check(!SteamConsole.HasOpenTransfer(disconnected)
            && SteamConsole.Observe(disconnected, 236394, "123").Error is not null,
            "Steam's unnumbered connection error kept the sole request active.");
        Check(SteamConsole.HasOpenTransfer([disconnected[0], "Downloading depot 236391 (1 files, 1024 bytes) ...", disconnected[1]]),
            "An ambiguous Steam error incorrectly closed multiple transfers.");
        Check(SteamConsole.Observe([disconnected[1]], 236394, "123", exclusiveRequest: true).Error is not null
            && SteamConsole.Observe([disconnected[1]], 236394, "123").Error is null,
            "A manifest failure before the start line was lost or attributed without an exclusive request.");
        Check(SteamConsole.Observe(["Downloading depot 236391 (1 files, 1024 bytes) ...", disconnected[1]],
            236394, "123", exclusiveRequest: true).Error is null,
            "A different depot's unnumbered error was attributed to the metadata request.");
        Console.WriteLine("PASS Steam desktop commands, local context, filter receipts and disconnect logs");
    }

    private sealed class TestMetadataSource(Func<BuildSpec, CancellationToken, Task<string>> read) : IHistoricalMetadataSource
    {
        public Task<string> ReadVersionAsync(BuildSpec build, CancellationToken token) => read(build, token);
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
