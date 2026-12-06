using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Xml;

namespace WTReplay
{
    public sealed class ClientInfo
    {
        internal ClientInfo(string directoryPath, string executablePath, string gameVersion,
                            string resourceProfile, string missingCoreResource)
        {
            DirectoryPath = directoryPath;
            ExecutablePath = executablePath;
            GameVersion = gameVersion;
            ResourceProfile = resourceProfile;
            MissingCoreResource = missingCoreResource;
        }

        public string DirectoryPath { get; private set; }
        public string ExecutablePath { get; private set; }
        public string GameVersion { get; private set; }
        public string ResourceProfile { get; private set; }
        public string MissingCoreResource { get; private set; }
        public bool HasCoreResources { get { return MissingCoreResource == null; } }

        public string DisplayName
        {
            get
            {
                string name = Path.GetFileName(DirectoryPath);
                if (String.IsNullOrEmpty(name))
                    name = DirectoryPath;

                string[] nameParts = name.Split(' ', '-', '_', '(', ')', '[', ']', '（', '）');
                string label = name;
                if (GameVersion != null && Array.IndexOf(nameParts, GameVersion) < 0)
                    label += " · " + GameVersion;

                string profileLabel = null;
                if (ResourceProfile == ClientCatalog.FullProfile)
                    profileLabel = "完整档";
                if (profileLabel != null && !Array.Exists(nameParts, part =>
                    String.Equals(part, ResourceProfile, StringComparison.OrdinalIgnoreCase) || part == profileLabel))
                    label += " · " + profileLabel;
                return label;
            }
        }

        public string GetMissingReplayResource(string mapPath)
        {
            if (!HasCoreResources)
                return MissingCoreResource;
            if (String.IsNullOrWhiteSpace(mapPath))
                return null;

            ReplayReader.ValidateMapPath(mapPath);
            string relative = mapPath.Replace('/', Path.DirectorySeparatorChar);
            return ClientCatalog.HasFile(Path.Combine(DirectoryPath, relative)) ? null : mapPath;
        }
    }

    public sealed class ClientCatalog
    {
        public const string FullProfile = "full";
        public const string UnknownProfile = "unknown";

        private const int MaxCatalogCharacters = 1024 * 1024;
        private const int MaxYupBytes = 64 * 1024 * 1024;
        private readonly string catalogFile;
        private readonly string mutexName;

        public ClientCatalog(string catalogFile)
        {
            this.catalogFile = Path.GetFullPath(catalogFile);
            using (SHA256 hash = SHA256.Create())
            {
                byte[] path = Encoding.UTF8.GetBytes(this.catalogFile.ToUpperInvariant());
                mutexName = @"Local\WTReplay.ClientCatalog." + BitConverter.ToString(hash.ComputeHash(path)).Replace("-", "");
            }
        }

        public IList<ClientInfo> Load(string discoveryDirectory)
        {
            var clients = new List<ClientInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string directory in ReadCatalog())
                AddAvailable(directory, clients, seen);
            foreach (ClientInfo client in Discover(discoveryDirectory))
            {
                if (seen.Add(client.DirectoryPath))
                    clients.Add(client);
            }
            return clients.AsReadOnly();
        }

        public static IList<ClientInfo> Discover(string discoveryDirectory)
        {
            var clients = new List<ClientInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string directory in DiscoverDirectories(discoveryDirectory))
                AddAvailable(directory, clients, seen);
            return clients.AsReadOnly();
        }

        internal static IEnumerable<string> DiscoverDirectories(string discoveryDirectory)
        {
            if (String.IsNullOrWhiteSpace(discoveryDirectory) || !Directory.Exists(discoveryDirectory))
                yield break;

            foreach (string directory in Directory.GetDirectories(discoveryDirectory))
            {
                bool isOrdinaryDirectory;
                try
                {
                    isOrdinaryDirectory = (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0;
                }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }

                if (isOrdinaryDirectory) yield return directory;
            }
        }

        public ClientInfo Add(string directoryPath)
        {
            ClientInfo client = Inspect(directoryPath);
            using (var mutex = new Mutex(false, mutexName))
            {
                try
                {
                    if (!mutex.WaitOne(TimeSpan.FromSeconds(5)))
                        throw new IOException("客户端登记正在被另一个窗口使用，请稍后再试。");
                }
                catch (AbandonedMutexException)
                {
                    // WaitOne transfers ownership when the previous instance quits unexpectedly.
                }

                try
                {
                    List<string> paths = ReadCatalog();
                    if (!paths.Exists(path => String.Equals(path, client.DirectoryPath,
                                                            StringComparison.OrdinalIgnoreCase)))
                    {
                        paths.Add(client.DirectoryPath);
                        WriteCatalog(paths);
                    }
                }
                finally
                {
                    mutex.ReleaseMutex();
                }
            }
            return client;
        }

        public static ClientInfo Inspect(string directoryPath)
        {
            string root = NormalizeDirectory(directoryPath);
            if (!Directory.Exists(root))
                throw new DirectoryNotFoundException("找不到所选的客户端目录。");

            string executable = Path.Combine(root, "win64", "aces.exe");
            if (!HasFile(executable))
                executable = Path.Combine(root, "aces.exe");
            if (!HasFile(executable))
                throw new InvalidDataException("在此目录或 win64 子目录中找不到 aces.exe。请选择游戏根目录。");

            string version = ReadGameVersion(Path.Combine(root, "warthunder.yup"));
            string missingResource = null;
            if (!HasFile(Path.Combine(root, "aces.vromfs.bin")))
                missingResource = "aces.vromfs.bin";
            else if (!HasFile(Path.Combine(root, "game.vromfs.bin")))
                missingResource = "game.vromfs.bin";
            else if (!Directory.Exists(Path.Combine(root, "content")))
                missingResource = "content";

            string profile = UnknownProfile;
            if (version == "2.57.1.126" && missingResource == null)
            {
                bool hasHighTextures = HasGamePacks(root, "hq_tex");
                bool hasCockpits = HasGamePacks(root, "pkg_cockpits");
                if (hasHighTextures && hasCockpits)
                    profile = FullProfile;
                else if (!hasHighTextures && !hasCockpits && HasGamePacks(root, "pkg_infantry_hq"))
                    missingResource = "content.hq";
            }

            return new ClientInfo(root, executable, version, profile, missingResource);
        }

        public static ProcessStartInfo CreateStartInfo(ClientInfo client, string replayPath)
        {
            if (client == null)
                throw new ArgumentNullException("client");
            string replay = Path.GetFullPath(replayPath);
            if (!String.Equals(Path.GetExtension(replay), ".wrpl", StringComparison.OrdinalIgnoreCase) || !HasFile(replay))
                throw new FileNotFoundException("找不到可读取的 .wrpl 录像文件。", replay);
            if (!HasFile(client.ExecutablePath))
                throw new FileNotFoundException("客户端的 aces.exe 已移动或不可访问。", client.ExecutablePath);

            return new ProcessStartInfo
            {
                FileName = client.ExecutablePath,
                WorkingDirectory = client.DirectoryPath,
                Arguments = "-replay " + QuoteWindowsArgument(replay),
                UseShellExecute = false
            };
        }

        internal static bool HasFile(string path)
        {
            var file = new FileInfo(path);
            return file.Exists && file.Length > 0;
        }

        private static bool HasGamePacks(string root, string directory)
        {
            string resource = Path.Combine(root, "content.hq", directory, "res");
            return Directory.Exists(resource) &&
                   Directory.GetFiles(resource, "*.bin", SearchOption.TopDirectoryOnly).Length > 0;
        }

        private static void AddAvailable(string directory, IList<ClientInfo> clients, HashSet<string> seen)
        {
            try
            {
                ClientInfo client = Inspect(directory);
                if (seen.Add(client.DirectoryPath))
                    clients.Add(client);
            }
            catch (InvalidDataException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal static string NormalizeDirectory(string directory)
        {
            if (String.IsNullOrWhiteSpace(directory))
                throw new ArgumentException("请选择客户端目录。", "directory");
            string full = Path.GetFullPath(directory);
            return full.Length == Path.GetPathRoot(full).Length
                ? full
                : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private List<string> ReadCatalog()
        {
            var paths = new List<string>();
            try
            {
                var settings = new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    IgnoreComments = true,
                    MaxCharactersInDocument = MaxCatalogCharacters
                };
                using (var stream = new FileStream(catalogFile, FileMode.Open, FileAccess.Read,
                                                  FileShare.Read | FileShare.Delete))
                using (var reader = XmlReader.Create(stream, settings))
                {
                    reader.MoveToContent();
                    if (reader.LocalName != "clients" || reader.NamespaceURI.Length != 0 ||
                        reader.GetAttribute("version") != "1")
                        throw new InvalidDataException("无法识别客户端登记文件格式。");
                    bool isEmpty = reader.IsEmptyElement;
                    reader.ReadStartElement("clients");
                    if (!isEmpty)
                    {
                        while (reader.MoveToContent() == XmlNodeType.Element)
                        {
                            string path = reader.ReadElementContentAsString("directory", "");
                            if (String.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
                                throw new InvalidDataException("客户端登记文件中有无效路径。");
                            string normalized = NormalizeDirectory(path);
                            if (!String.Equals(path, normalized, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException("客户端登记文件中有无效路径。");
                            paths.Add(normalized);
                        }
                        reader.ReadEndElement();
                    }
                    if (reader.MoveToContent() != XmlNodeType.None)
                        throw new InvalidDataException("客户端登记文件中存在额外内容。");
                }
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (XmlException error)
            {
                throw new InvalidDataException("客户端登记文件无法读取，原文件已保留。", error);
            }
            catch (ArgumentException error)
            {
                throw new InvalidDataException("客户端登记文件中有无效路径，原文件已保留。", error);
            }
            return paths;
        }

        private void WriteCatalog(IEnumerable<string> paths)
        {
            string directory = Path.GetDirectoryName(catalogFile);
            Directory.CreateDirectory(directory);
            string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                var settings = new XmlWriterSettings { Indent = true, Encoding = new UTF8Encoding(false) };
                using (XmlWriter writer = XmlWriter.Create(temporary, settings))
                {
                    writer.WriteStartElement("clients");
                    writer.WriteAttributeString("version", "1");
                    foreach (string path in paths)
                        writer.WriteElementString("directory", path);
                    writer.WriteEndElement();
                }

                if (File.Exists(catalogFile))
                    File.Replace(temporary, catalogFile, null);
                else
                    File.Move(temporary, catalogFile);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }

        private static string QuoteWindowsArgument(string value)
        {
            var quoted = new StringBuilder("\"");
            int slashes = 0;
            foreach (char character in value)
            {
                if (character == '\\')
                {
                    slashes++;
                    continue;
                }
                if (character == '"')
                    quoted.Append('\\', slashes + 1);
                quoted.Append('\\', slashes);
                quoted.Append(character);
                slashes = 0;
            }
            quoted.Append('\\', slashes * 2);
            return quoted.Append('"').ToString();
        }

        public static string ReadGameVersion(string path)
        {
            try
            {
                using (var stream = File.OpenRead(path))
                using (var reader = new BinaryReader(stream))
                {
                    long length = stream.Length;
                    if (length == 0 || length > MaxYupBytes)
                        return null;
                    return new YupReader(reader.ReadBytes((int)length)).ReadVersion();
                }
            }
            catch (InvalidDataException) { return null; }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        private sealed class YupReader
        {
            private readonly byte[] buffer;
            private int position;

            public YupReader(byte[] buffer)
            {
                this.buffer = buffer;
            }

            public string ReadVersion()
            {
                Expect('d');
                string infoVersion = null;
                string rootVersion = null;
                string yupVersion = null;
                bool foundInfo = false;
                bool foundYup = false;
                while (Peek() != 'e')
                {
                    string key = ReadText(128);
                    if (key == "info")
                    {
                        if (foundInfo)
                            throw InvalidYup();
                        foundInfo = true;
                        infoVersion = ReadVersionDictionary();
                    }
                    else if (key == "version")
                    {
                        if (rootVersion != null) throw InvalidYup();
                        rootVersion = ReadVersionValue();
                    }
                    else if (key == "yup")
                    {
                        if (foundYup) throw InvalidYup();
                        foundYup = true;
                        if (Peek() == 'd') yupVersion = ReadVersionDictionary();
                        else SkipValue(0);
                    }
                    else
                        SkipValue(0);
                }
                Expect('e');
                string version = infoVersion ?? rootVersion ?? yupVersion;
                Version parsed;
                return position == buffer.Length && Version.TryParse(version, out parsed) && parsed.Revision >= 0 &&
                       parsed.ToString() == version ? version : null;
            }

            private string ReadVersionDictionary()
            {
                Expect('d');
                string version = null;
                while (Peek() != 'e')
                {
                    if (ReadText(128) == "version")
                    {
                        if (version != null)
                            throw InvalidYup();
                        version = ReadVersionValue();
                    }
                    else
                        SkipValue(0);
                }
                Expect('e');
                return version;
            }

            private string ReadVersionValue()
            {
                if (IsDigit(Peek()))
                {
                    int length = ReadString();
                    return length <= 64 ? Encoding.ASCII.GetString(buffer, position - length, length) : String.Empty;
                }
                SkipValue(0);
                return String.Empty;
            }

            private void SkipValue(int depth)
            {
                if (depth > 64)
                    throw InvalidYup();
                byte token = Peek();
                if (token == 'l' || token == 'd')
                {
                    position++;
                    while (Peek() != 'e')
                    {
                        if (token == 'd')
                            ReadString();
                        SkipValue(depth + 1);
                    }
                    Expect('e');
                }
                else if (token == 'i')
                {
                    position++;
                    if (Peek() == '-')
                        position++;
                    if (!IsDigit(Peek()))
                        throw InvalidYup();
                    while (IsDigit(Peek()))
                        position++;
                    Expect('e');
                }
                else
                    ReadString();
            }

            private string ReadText(int limit)
            {
                int length = ReadString();
                if (length > limit)
                    throw InvalidYup();
                return Encoding.ASCII.GetString(buffer, position - length, length);
            }

            private int ReadString()
            {
                if (!IsDigit(Peek()))
                    throw InvalidYup();
                int length = 0;
                while (IsDigit(Peek()))
                {
                    long value = 10L * length + buffer[position++] - '0';
                    if (value > buffer.Length)
                        throw InvalidYup();
                    length = (int)value;
                }
                Expect(':');
                if (length > buffer.Length - position)
                    throw InvalidYup();
                position += length;
                return length;
            }

            private byte Peek()
            {
                if (position >= buffer.Length)
                    throw InvalidYup();
                return buffer[position];
            }

            private void Expect(char token)
            {
                if (Peek() != token)
                    throw InvalidYup();
                position++;
            }

            private static bool IsDigit(byte token)
            {
                return token >= '0' && token <= '9';
            }

            private static InvalidDataException InvalidYup()
            {
                return new InvalidDataException("无法读取 warthunder.yup 清单。");
            }
        }
    }
}
