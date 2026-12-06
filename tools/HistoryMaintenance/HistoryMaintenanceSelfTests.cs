using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using WTReplay.Core;
using WTReplay.Infrastructure;

internal static partial class HistoryMaintenanceSelfTests
{
    private const uint PayloadMagic = 0x71F617D0;
    private const uint MetadataMagic = 0x1F4812BE;
    private const uint SignatureMagic = 0x1B81B817;
    private const uint EndMagic = 0x32C415AB;

    internal static void Run(string root)
    {
        string fixture = Path.Combine(Path.GetFullPath(root), "generator-regression-" + Guid.NewGuid().ToString("N"));
        string steamRoot = Directory.CreateDirectory(Path.Combine(fixture, "steam")).FullName;
        string depotCache = Directory.CreateDirectory(Path.Combine(steamRoot, "depotcache")).FullName;
        string yupRoot = Directory.CreateDirectory(Path.Combine(fixture, "yup", "existing-client-copy")).FullName;

        try
        {
            CheckSteamDownloadConnection(fixture);
            CheckSteamLoginLog(fixture);
            CheckDeletionConfirmations(fixture).GetAwaiter().GetResult();
            var parsedHistory = SteamHistoryBuildCatalog.Parse(
            [
                ("content_log.txt", 5, "[2026-01-01 08:00:00] AppID 236390 finished update, 2 mounted depots (BuildID 10001) : 236394 (20001),236391 (30001),"),
                ("content_log.txt", 6, "[2026-01-02 08:00:00] AppID 236390 finished update, 1 mounted depots (BuildID 10003) : 236394 (20003),")
            ]);
            Check(parsedHistory.Count == 1 && parsedHistory[0].BuildId == "10001"
                && parsedHistory[0].ProgramManifest == "20001" && parsedHistory[0].ResourceManifest == "30001",
                "Steam history parsing accepted an incomplete or mismatched two-depot build.");
            string logDirectory = Directory.CreateDirectory(Path.Combine(steamRoot, "logs")).FullName;
            string currentLog = Path.Combine(logDirectory, "content_log.txt");
            File.WriteAllText(currentLog, "[2026-01-03 08:00:00] AppID 236390 finished update, 2 mounted depots (BuildID 10002) : 236394 (20002),236391 (30002),\n");
            using (new FileStream(currentLog, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            {
                var sharedScan = SteamHistoryBuildCatalog.ScanDetailed(steamRoot);
                Check(sharedScan.Candidates.Any(candidate => candidate.BuildId == "10002")
                    && sharedScan.Warnings.Count == 0,
                    "An actively written Steam content log could not be scanned with shared read access.");
            }

            string previousLog = Path.Combine(logDirectory, "content_log.previous.txt");
            File.WriteAllText(previousLog, "[2026-01-04 08:00:00] AppID 236390 finished update, 2 mounted depots (BuildID 10004) : 236394 (20004),236391 (30004),\n");
            using (new FileStream(currentLog, FileMode.Open, FileAccess.Write, FileShare.Write))
            {
                var partialScan = SteamHistoryBuildCatalog.ScanDetailed(steamRoot);
                Check(partialScan.Candidates.Any(candidate => candidate.BuildId == "10004")
                    && partialScan.Warnings.Any(warning => warning.Contains("content_log.txt", StringComparison.Ordinal)),
                    "A locked active log prevented scanning and retaining candidates from the readable previous log.");
            }
            string historyCatalogPath = Path.Combine(fixture, "historical-builds.json");
            var verifiedHistory = parsedHistory[0] with
            {
                GameVersion = "2.0.0.1",
                Status = HistoricalBuildResolutionStatus.Verified
            };
            var savedHistory = HistoricalBuildCatalog.MergeAndSave(historyCatalogPath, [verifiedHistory]);
            savedHistory = HistoricalBuildCatalog.MergeAndSave(historyCatalogPath, parsedHistory);
            Check(savedHistory.Count == 1 && savedHistory[0].Status == HistoricalBuildResolutionStatus.Verified
                && HistoricalBuildCatalog.Load(historyCatalogPath)[0].GameVersion == "2.0.0.1",
                "A rescan overwrote the verified build version or the saved history catalog could not be reopened.");

            var historical = new BuildSpec
            {
                SteamRecordedOn = new DateOnly(2026, 1, 1),
                Id = "10001",
                GameVersion = "2.0.0.1",
                ProgramManifest = "20001",
                ResourceManifest = "30001"
            };
            byte[] yup = CreateYup(historical.GameVersion);
            File.WriteAllBytes(Path.Combine(yupRoot, "warthunder.yup"), yup);
            string rootVersionYupPath = Path.Combine(fixture, "root-version.warthunder.yup");
            File.WriteAllBytes(rootVersionYupPath, CreateRootVersionYup(historical.GameVersion));
            Check(HistoricalVersionMetadata.ReadVersion(rootVersionYupPath) == historical.GameVersion,
                "A YUP with its version at the root was not recognized.");
            string nestedVersionYupPath = Path.Combine(fixture, "nested-version.warthunder.yup");
            File.WriteAllBytes(nestedVersionYupPath, CreateNestedVersionYup(historical.GameVersion));
            Check(HistoricalVersionMetadata.ReadVersion(nestedVersionYupPath) == historical.GameVersion,
                "A YUP with its version in the yup block was not recognized.");

            var programFiles = new[]
            {
                FixtureFile.Create("win64/aces.exe", [1, 2]),
                FixtureFile.Create("warthunder.yup", yup)
            };
            var resourceFiles = new[]
            {
                FixtureFile.Create("content/base.bin", [3, 4, 5]),
                FixtureFile.Create("content.hq/hq_tex/high.bin", [6]),
                FixtureFile.Create("content.hq/hq_tex/res/deep/high.bin", [11]),
                FixtureFile.Create("content.hq/pkg_cockpits/res/deep/cockpit.bin", [12]),
                FixtureFile.Create("patch/content.hq/hq_tex/res/deep/high.bin", [13]),
                FixtureFile.Create("patch/content.hq/pkg_cockpits/high.bin", [7]),
                FixtureFile.Create("patch/content.hq/pkg_cockpits/res/deep/cockpit.bin", [14]),
                FixtureFile.Create("sound/_dialogs_en.bank", [8]),
                FixtureFile.Create("sound/keep.bank", [9, 10])
            };
            File.WriteAllBytes(Path.Combine(depotCache, $"{236394}_{historical.ProgramManifest}.manifest"),
                CreateSteamManifest(236394, ulong.Parse(historical.ProgramManifest), programFiles));
            File.WriteAllBytes(Path.Combine(depotCache, $"{236391}_{historical.ResourceManifest}.manifest"),
                CreateSteamManifest(236391, ulong.Parse(historical.ResourceManifest), resourceFiles));

            CheckBackgroundVerification(fixture, historical, yup).GetAwaiter().GetResult();
            CheckHistoryCacheImport(fixture, historical, steamRoot, yupRoot, yup).GetAwaiter().GetResult();
            CheckDownloadManifestCache(fixture, historical, programFiles, resourceFiles).GetAwaiter().GetResult();
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(fixture, recursive: true);
        }
    }

    private static byte[] CreateYup(string gameVersion)
    {
        using var stream = new MemoryStream();
        stream.Write("d4:infod7:version"u8);
        WriteBencodeText(stream, gameVersion);
        stream.Write("ee"u8);
        return stream.ToArray();
    }

    private static byte[] CreateRootVersionYup(string gameVersion)
    {
        using var stream = new MemoryStream();
        stream.Write("d4:infode7:version"u8);
        WriteBencodeText(stream, gameVersion);
        stream.WriteByte((byte)'e');
        return stream.ToArray();
    }

    private static byte[] CreateNestedVersionYup(string gameVersion)
    {
        using var stream = new MemoryStream();
        stream.Write("d4:infode3:yupd7:version"u8);
        WriteBencodeText(stream, gameVersion);
        stream.Write("11:yup_versioni2eee"u8);
        return stream.ToArray();
    }

    private static void WriteBencodeText(Stream stream, string value)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(value);
        byte[] length = Encoding.ASCII.GetBytes(bytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":");
        stream.Write(length);
        stream.Write(bytes);
    }

    private static byte[] CreateSteamManifest(uint depot, ulong manifest, IReadOnlyList<FixtureFile> files)
    {
        using var payload = new MemoryStream();
        foreach (FixtureFile file in files)
        {
            using var entry = new MemoryStream();
            WriteBytes(entry, 1, Encoding.UTF8.GetBytes(file.Path.Replace('/', '\\')));
            WriteVarint(entry, 2, (ulong)file.Bytes.Length);
            WriteVarint(entry, 3, 0);
            WriteBytes(entry, 5, file.Sha1);
            WriteBytes(payload, 1, entry.ToArray());
        }

        using var metadata = new MemoryStream();
        WriteVarint(metadata, 1, depot);
        WriteVarint(metadata, 2, manifest);
        WriteVarint(metadata, 4, 0);
        WriteVarint(metadata, 5, (ulong)files.Sum(file => file.Bytes.Length));
        WriteVarint(metadata, 6, 0);

        using var result = new MemoryStream();
        WriteSection(result, PayloadMagic, payload.ToArray());
        WriteSection(result, MetadataMagic, metadata.ToArray());
        WriteSection(result, SignatureMagic, []);
        WriteUInt32(result, EndMagic);
        return result.ToArray();
    }

    private static void WriteSection(Stream stream, uint magic, byte[] content)
    {
        WriteUInt32(stream, magic);
        WriteUInt32(stream, (uint)content.Length);
        stream.Write(content);
    }

    private static void WriteUInt32(Stream stream, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteBytes(Stream stream, int field, byte[] value)
    {
        WriteRawVarint(stream, (ulong)((field << 3) | 2));
        WriteRawVarint(stream, (ulong)value.Length);
        stream.Write(value);
    }

    private static void WriteVarint(Stream stream, int field, ulong value)
    {
        WriteRawVarint(stream, (ulong)(field << 3));
        WriteRawVarint(stream, value);
    }

    private static void WriteRawVarint(Stream stream, ulong value)
    {
        while (value >= 0x80)
        {
            stream.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }
        stream.WriteByte((byte)value);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed record FixtureFile(string Path, byte[] Bytes, byte[] Sha1)
    {
        internal static FixtureFile Create(string path, byte[] bytes) => new(path, bytes, SHA1.HashData(bytes));
    }
}
