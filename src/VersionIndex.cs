using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security;
using System.Security.Cryptography;

namespace WTReplay
{
    [DataContract]
    internal sealed class VersionIndex
    {
        [DataMember(Name = "schemaVersion", IsRequired = true)]
        private int SchemaVersion { get; set; }

        [DataMember(Name = "versions", IsRequired = true)]
        private List<VersionRecord> Versions { get; set; }

        [DataMember(Name = "verifiedAlternates", IsRequired = true)]
        private List<VerifiedAlternate> VerifiedAlternates { get; set; }

        [DataMember(Name = "verifiedRanges")]
        private List<VerifiedRange> VerifiedRanges { get; set; }

        public int BuildCount { get { return Versions.Count; } }
        public IList<VersionRecord> Builds { get { return Versions.AsReadOnly(); } }
        public int AlternateCount { get { return VerifiedAlternates.Count; } }
        public int RangeCount { get { return VerifiedRanges == null ? 0 : VerifiedRanges.Count; } }

        public static VersionIndex Load(string jsonPath)
        {
            VersionIndex index;
            var serializer = new DataContractJsonSerializer(typeof(VersionIndex));
            using (var stream = File.OpenRead(jsonPath))
            {
                try
                {
                    index = (VersionIndex)serializer.ReadObject(stream);
                }
                catch (SerializationException error)
                {
                    throw new InvalidDataException("版本索引无法读取。", error);
                }
            }

            if (index == null || index.SchemaVersion != 1
                || index.Versions == null || index.VerifiedAlternates == null)
            {
                throw new InvalidDataException("版本索引格式不受支持。");
            }

            index.Validate();
            return index;
        }

        public VersionRecord Find(string version)
        {
            return Versions.Find(entry => entry.GameVersion == version);
        }

        public IList<VersionRecord> FindAll(string version)
        {
            return Versions.FindAll(entry => entry.GameVersion == version).AsReadOnly();
        }

        public VersionRecord FindBuild(string buildId)
        {
            return Versions.Find(entry => entry.BuildId == buildId);
        }

        public VerifiedAlternate FindVerifiedAlternate(string recordedVersion, string replayPath)
        {
            var matches = FindVerifiedAlternates(recordedVersion, replayPath);
            return matches.Count == 0 ? null : matches[0];
        }

        public IList<VerifiedAlternate> FindVerifiedAlternates(string recordedVersion, string replayPath)
        {
            if (!VerifiedAlternates.Exists(entry => entry.RecordedVersion == recordedVersion))
            {
                return new VerifiedAlternate[0];
            }

            using (var stream = File.OpenRead(replayPath))
            {
                long size = stream.Length;
                if (!VerifiedAlternates.Exists(entry =>
                    entry.RecordedVersion == recordedVersion && entry.SampleBytes == size))
                {
                    return new VerifiedAlternate[0];
                }

                string digest = ComputeSha256(stream);
                return VerifiedAlternates.FindAll(entry => entry.RecordedVersion == recordedVersion
                    && entry.SampleBytes == size
                    && String.Equals(entry.Sha256, digest, StringComparison.OrdinalIgnoreCase)).AsReadOnly();
            }
        }

        public static string GetSteamDownloadGuidance()
        {
            return "在平时使用的 Steam 桌面客户端控制台中逐条执行命令。先核对下载位置、磁盘余量和目录联接的实际目标。"
                + "Steam 通常将文件写入其安装目录下的 steamapps\\content\\app_236390\\depot_236394 和 depot_236391。"
                + "若 app_236390 当前指向另一个历史构建的暂存目录，先为本次下载准备独立的暂存位置。"
                + "下载完成后，把同一 Build 的两个 Depot 合到独立游戏目录，再导入该目录。";
        }

        public IEnumerable<VerifiedRange> FindVerifiedRanges(string version, uint protocol, string map)
        {
            if (VerifiedRanges == null)
                yield break;
            foreach (var range in VerifiedRanges)
            {
                if (range.Covers(version, protocol, map))
                    yield return range;
            }
        }

        private void Validate()
        {
            var builds = new HashSet<string>(StringComparer.Ordinal);
            foreach (VersionRecord entry in Versions)
            {
                DateTime recorded;
                if (entry == null || !IsGameVersion(entry.GameVersion)
                    || (entry.SteamRecordedOn != null && !DateTime.TryParseExact(entry.SteamRecordedOn,
                        "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out recorded))
                    || !IsPositiveDecimal(entry.BuildId) || !IsPositiveDecimal(entry.ProgramManifestId)
                    || !IsPositiveDecimal(entry.ResourceManifestId) || !builds.Add(entry.BuildId))
                {
                    throw new InvalidDataException("版本索引中有无效或重复的 Steam 构建。");
                }
            }

            foreach (VerifiedAlternate alternate in VerifiedAlternates)
            {
                if (alternate == null || !IsGameVersion(alternate.RecordedVersion)
                    || alternate.RecordedVersion == alternate.ClientVersion
                    || !Versions.Exists(entry => entry.GameVersion == alternate.ClientVersion
                        && entry.BuildId == alternate.ClientBuildId)
                    || alternate.ResourceProfile != ClientCatalog.FullProfile || alternate.SampleBytes <= 0
                    || !IsSha256(alternate.Sha256) || !IsSha256(alternate.ClientExecutableSha256)
                    || !IsSha256(alternate.ClientManifestSha256))
                {
                    throw new InvalidDataException("版本索引中有无效的跨补丁播放记录。");
                }
            }

            if (VerifiedRanges == null)
                return;
            foreach (VerifiedRange range in VerifiedRanges)
            {
                DateTime verified;
                if (range == null || range.RecordedVersions == null || range.RecordedVersions.Count == 0
                    || !range.RecordedVersions.TrueForAll(IsGameVersion)
                    || !Versions.Exists(entry => entry.BuildId == range.ClientBuildId
                        && !range.RecordedVersions.Contains(entry.GameVersion))
                    || range.ResourceProfile != ClientCatalog.FullProfile
                    || (range.Protocol.HasValue && range.Protocol.Value == 0)
                    || (range.Maps != null && (range.Maps.Count == 0 || !range.Maps.TrueForAll(IsReplayMap)))
                    || String.IsNullOrWhiteSpace(range.Source)
                    || !DateTime.TryParseExact(range.VerifiedOn, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out verified)
                    || !IsSha256(range.ClientExecutableSha256) || !IsSha256(range.ClientManifestSha256))
                {
                    throw new InvalidDataException("版本索引中有无效的版本范围兼容记录。");
                }
            }
        }

        private static bool IsReplayMap(string map)
        {
            if (String.IsNullOrWhiteSpace(map) || !map.StartsWith("levels/", StringComparison.OrdinalIgnoreCase)
                || map.IndexOfAny(new[] { '\\', ':' }) >= 0)
                return false;
            foreach (string segment in map.Split('/'))
            {
                if (segment.Length == 0 || segment == "." || segment == ".."
                    || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    return false;
            }
            return true;
        }

        private static bool IsGameVersion(string value)
        {
            Version result;
            return Version.TryParse(value, out result) && result.Revision >= 0;
        }

        private static bool IsPositiveDecimal(string value)
        {
            ulong result;
            return UInt64.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out result)
                && result > 0;
        }

        private static bool IsSha256(string value)
        {
            if (value == null || value.Length != 64)
            {
                return false;
            }

            foreach (char character in value)
            {
                if (!Uri.IsHexDigit(character))
                {
                    return false;
                }
            }

            return true;
        }

        internal static string ComputeSha256(Stream stream)
        {
            using (var sha = SHA256.Create())
            {
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", String.Empty);
            }
        }
    }

    [DataContract]
    internal sealed class VersionRecord
    {
        [DataMember(Name = "gameVersion", IsRequired = true)]
        public string GameVersion { get; private set; }

        [DataMember(Name = "buildId", IsRequired = true)]
        public string BuildId { get; private set; }

        [DataMember(Name = "steamRecordedOn")]
        public string SteamRecordedOn { get; private set; }

        [DataMember(Name = "programManifestId", IsRequired = true)]
        public string ProgramManifestId { get; private set; }

        [DataMember(Name = "resourceManifestId", IsRequired = true)]
        public string ResourceManifestId { get; private set; }

        [DataMember(Name = "playbackStatus", IsRequired = true)]
        public string PlaybackStatus { get; private set; }

        [DataMember(Name = "estimatedFullDiskGiB")]
        public double? EstimatedFullDiskGiB { get; private set; }

        [DataMember(Name = "estimatedFullDownloadGiB")]
        public double? EstimatedFullDownloadGiB { get; private set; }

        public string GetSteamCommands()
        {
            return "download_depot 236390 236394 " + ProgramManifestId + Environment.NewLine
                + "download_depot 236390 236391 " + ResourceManifestId;
        }
    }

    [DataContract]
    internal sealed class VerifiedAlternate
    {
        [DataMember(Name = "recordedVersion", IsRequired = true)]
        public string RecordedVersion { get; private set; }

        [DataMember(Name = "clientVersion", IsRequired = true)]
        public string ClientVersion { get; private set; }

        [DataMember(Name = "clientBuildId", IsRequired = true)]
        public string ClientBuildId { get; private set; }

        [DataMember(Name = "resourceProfile", IsRequired = true)]
        public string ResourceProfile { get; private set; }

        [DataMember(Name = "sampleName", IsRequired = true)]
        public string SampleName { get; private set; }

        [DataMember(Name = "sampleBytes", IsRequired = true)]
        public long SampleBytes { get; private set; }

        [DataMember(Name = "sha256", IsRequired = true)]
        public string Sha256 { get; private set; }

        [DataMember(Name = "clientExecutableSha256", IsRequired = true)]
        public string ClientExecutableSha256 { get; private set; }

        [DataMember(Name = "clientManifestSha256", IsRequired = true)]
        public string ClientManifestSha256 { get; private set; }

        public bool MatchesInstalledBuild(ClientInfo client)
        {
            return client != null && client.GameVersion == ClientVersion && client.ResourceProfile == ResourceProfile
                && InstalledBuildProof.Matches(client, ClientExecutableSha256, ClientManifestSha256);
        }
    }

    [DataContract]
    internal sealed class VerifiedRange
    {
        [DataMember(Name = "recordedVersions", IsRequired = true)]
        public List<string> RecordedVersions { get; private set; }

        [DataMember(Name = "clientBuildId", IsRequired = true)]
        public string ClientBuildId { get; private set; }

        [DataMember(Name = "resourceProfile", IsRequired = true)]
        public string ResourceProfile { get; private set; }

        [DataMember(Name = "protocol")]
        public uint? Protocol { get; private set; }

        [DataMember(Name = "maps")]
        public List<string> Maps { get; private set; }

        [DataMember(Name = "source", IsRequired = true)]
        public string Source { get; private set; }

        [DataMember(Name = "verifiedOn", IsRequired = true)]
        public string VerifiedOn { get; private set; }

        [DataMember(Name = "clientExecutableSha256", IsRequired = true)]
        public string ClientExecutableSha256 { get; private set; }

        [DataMember(Name = "clientManifestSha256", IsRequired = true)]
        public string ClientManifestSha256 { get; private set; }

        public bool Covers(string version, uint protocol, string map)
        {
            return RecordedVersions.Contains(version) && (!Protocol.HasValue || Protocol.Value == protocol)
                && (Maps == null || Maps.Exists(value => String.Equals(value, map, StringComparison.OrdinalIgnoreCase)));
        }
    }

    internal static class InstalledBuildProof
    {
        public static bool Matches(ClientInfo client, string executableSha256, string manifestSha256)
        {
            if (client == null || !client.HasCoreResources)
                return false;
            try
            {
                return FileMatches(Path.Combine(client.DirectoryPath, "warthunder.yup"), manifestSha256)
                    && FileMatches(client.ExecutablePath, executableSha256);
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
            catch (SecurityException)
            {
                return false;
            }
        }

        private static bool FileMatches(string path, string expectedSha256)
        {
            using (var stream = File.OpenRead(path))
            {
                return String.Equals(VersionIndex.ComputeSha256(stream), expectedSha256,
                    StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
