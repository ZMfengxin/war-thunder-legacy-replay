using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace WTReplay
{
    public sealed class ReplayInfo
    {
        public string FilePath { get; private set; }
        public string GameVersion { get; private set; }
        public uint Protocol { get; private set; }
        public string Map { get; private set; }
        public DateTime? Date { get; private set; }
        public string Mission { get; private set; }

        internal ReplayInfo(string filePath, uint protocol, string gameVersion,
            string map, DateTime? date, string mission)
        {
            FilePath = filePath;
            Protocol = protocol;
            GameVersion = gameVersion;
            Map = map;
            Date = date;
            Mission = mission;
        }
    }

    public static class ReplayReader
    {
        private const uint Magic = 0x1000ACE5;
        private const int PrefixSize = 8;
        private const int MapOffset = 0x008;
        private const int MissionOffset = 0x18C;
        private const int TextFieldSize = 0x80;
        private const int DateOffset = 0x38C;
        private const int VersionOffset = 0x4CA;
        private const int HeaderWithVersionSize = VersionOffset + 8;
        private static readonly DateTime UnixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        public static ReplayInfo Read(string path)
        {
            string fullPath = Path.GetFullPath(path);
            using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = new BinaryReader(stream))
            {
                if (stream.Length < PrefixSize)
                    throw new InvalidDataException("录像文件头不完整。");

                if (reader.ReadUInt32() != Magic)
                    throw new InvalidDataException("文件缺少战争雷霆录像标识。");

                uint protocol = reader.ReadUInt32();
                if (protocol == 0)
                    throw new InvalidDataException("录像协议编号无效。");

                int headerSize = GetKnownHeaderSize(protocol);
                if (stream.Length <= (headerSize == 0 ? PrefixSize : headerSize))
                    throw new InvalidDataException("录像文件头或回放数据不完整。");

                if (headerSize == 0)
                    return new ReplayInfo(fullPath, protocol, null, null, null, null);

                stream.Position = 0;
                byte[] header = reader.ReadBytes(headerSize);
                if (header.Length != headerSize)
                    throw new InvalidDataException("录像文件头不完整。");

                string map = ReadText(header, MapOffset);
                ValidateMapPath(map);

                return new ReplayInfo(
                    fullPath,
                    protocol,
                    headerSize == HeaderWithVersionSize ? ReadVersion(header) : null,
                    map,
                    ReadDate(header),
                    ReadText(header, MissionOffset));
            }
        }

        public static void ValidateMapPath(string mapPath)
        {
            if (String.IsNullOrWhiteSpace(mapPath))
                return;

            string[] parts = mapPath.Split('/');
            if (parts.Length < 2 || !String.Equals(parts[0], "levels", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("录像中的地图资源路径无效。");

            foreach (string part in parts)
            {
                if (part.Length == 0 || part == "." || part == ".." || part.TrimEnd(' ', '.') != part)
                    throw new InvalidDataException("录像中的地图资源路径无效。");

                foreach (char character in part)
                {
                    if (Char.IsControl(character) || "<>:\"|?*\\/".IndexOf(character) >= 0)
                        throw new InvalidDataException("录像中的地图资源路径无效。");
                }
            }
        }

        private static int GetKnownHeaderSize(uint protocol)
        {
            // These protocol layouts were checked against local replay files.
            switch (protocol)
            {
                case 0x18BEC:
                case 0x18BEF:
                    return VersionOffset;
                case 0x18BFC:
                case 0x18BFE:
                case 0x18C0B:
                case 0x18C1C:
                case 0x18C2D:
                    return HeaderWithVersionSize;
                default:
                    return 0;
            }
        }

        private static string ReadVersion(byte[] header)
        {
            int build = ReadUInt16(header, VersionOffset);
            int patch = ReadUInt16(header, VersionOffset + 2);
            int minor = ReadUInt16(header, VersionOffset + 4);
            int major = ReadUInt16(header, VersionOffset + 6);
            if (major < 1 || major > 99 || minor > 999 || patch > 999)
                return null;

            return string.Format(CultureInfo.InvariantCulture, "{0}.{1}.{2}.{3}", major, minor, patch, build);
        }

        private static int ReadUInt16(byte[] header, int offset)
        {
            return header[offset] | (header[offset + 1] << 8);
        }

        private static DateTime? ReadDate(byte[] header)
        {
            uint seconds = (uint)header[DateOffset]
                | ((uint)header[DateOffset + 1] << 8)
                | ((uint)header[DateOffset + 2] << 16)
                | ((uint)header[DateOffset + 3] << 24);
            DateTime date = UnixEpoch.AddSeconds(seconds);
            if (date.Year < 2000 || date.Year > 2100)
                return null;

            return date.ToLocalTime();
        }

        private static string ReadText(byte[] header, int offset)
        {
            int end = Array.IndexOf(header, (byte)0, offset, TextFieldSize);
            if (end <= offset)
                return null;

            try
            {
                string value = StrictUtf8.GetString(header, offset, end - offset);
                foreach (char character in value)
                {
                    if (char.IsControl(character))
                        return null;
                }

                return value;
            }
            catch (DecoderFallbackException)
            {
                return null;
            }
        }
    }
}
