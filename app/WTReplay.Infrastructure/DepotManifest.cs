using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace WTReplay.Infrastructure;

internal sealed record DepotFile(string Path, long Size, byte[] Sha1)
{
    internal async Task<bool> MatchesAsync(string root, CancellationToken cancellationToken)
    {
        string path = DepotManifest.SafePath(root, Path);
        var info = new FileInfo(path);
        if (!info.Exists || info.Length != Size)
            return false;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        byte[] actual = await SHA1.HashDataAsync(stream, cancellationToken);
        return Sha1.AsSpan().SequenceEqual(actual);
    }
}

internal sealed record DepotManifest(long DiskBytes, long CompressedBytes, IReadOnlyList<DepotFile> Files)
{
    private const uint PayloadMagic = 0x71F617D0;
    private const uint MetadataMagic = 0x1F4812BE;
    private const uint SignatureMagic = 0x1B81B817;
    private const uint EndMagic = 0x32C415AB;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static DepotManifest? TryRead(string steamRoot, uint depot, string manifest, bool skipInvalidCache = false)
    {
        foreach (string cache in new[] { "depotcache", Path.Combine("steamapps", "depotcache") })
        {
            string path = Path.Combine(steamRoot, cache, $"{depot}_{manifest}.manifest");
            if (!File.Exists(path))
                continue;
            try
            {
                var info = new FileInfo(path);
                if (info.Length > 64 * 1024 * 1024)
                    throw new InvalidDataException($"Steam 清单过大：{depot} / {manifest}");
                return Parse(File.ReadAllBytes(path), depot, ulong.Parse(manifest));
            }
            catch (Exception error) when (skipInvalidCache
                && error is IOException or InvalidDataException or UnauthorizedAccessException or DecoderFallbackException)
            {
                // A stale or unreadable cache must not hide a valid copy in another location.
            }
        }
        return null;
    }

    internal static DepotManifest Parse(ReadOnlySpan<byte> bytes, uint depot, ulong manifest)
    {
        var sections = new Fields(bytes);
        var payload = new Fields(sections.Section(PayloadMagic));
        var metadata = new Fields(sections.Section(MetadataMagic));
        _ = sections.Section(SignatureMagic);
        if (sections.ReadUInt32() != EndMagic || !sections.End)
            throw new InvalidDataException("Steam 清单结尾无效。");

        ulong parsedDepot = 0, parsedManifest = 0, disk = 0, compressed = 0;
        bool encrypted = false;
        while (metadata.Next(out int name, out int type))
        {
            if (type != 0)
            {
                metadata.Skip(type);
                continue;
            }
            ulong value = metadata.Varint();
            switch (name)
            {
                case 1: parsedDepot = value; break;
                case 2: parsedManifest = value; break;
                case 4: encrypted = value != 0; break;
                case 5: disk = value; break;
                case 6: compressed = value; break;
            }
        }
        if (parsedDepot != depot || parsedManifest != manifest || encrypted || disk > long.MaxValue || compressed > long.MaxValue)
            throw new InvalidDataException("Steam 清单编号不匹配，或尚不能读取其中的路径。");

        var files = new Dictionary<string, DepotFile>(StringComparer.OrdinalIgnoreCase);
        while (payload.Next(out int key, out int kind))
        {
            if (key != 1 || kind != 2)
            {
                payload.Skip(kind);
                continue;
            }
            var entry = ReadFile(payload.Blob());
            if (entry is not null && !files.TryAdd(entry.Path, entry))
                throw new InvalidDataException($"Steam 清单包含重复路径：{entry.Path}");
        }
        if (files.Count == 0)
            throw new InvalidDataException("Steam 清单没有可核验文件。");
        return new DepotManifest((long)disk, (long)compressed, files.Values.ToArray());
    }

    private static DepotFile? ReadFile(ReadOnlySpan<byte> bytes)
    {
        var file = new Fields(bytes);
        string? filename = null;
        ulong size = 0;
        ulong flags = 0;
        byte[]? digest = null;
        bool link = false;
        while (file.Next(out int key, out int type))
        {
            switch (key, type)
            {
                case (1, 2): filename = StrictUtf8.GetString(file.Blob()); break;
                case (2, 0): size = file.Varint(); break;
                case (3, 0): flags = file.Varint(); break;
                case (5, 2): digest = file.Blob().ToArray(); break;
                case (7, 2): link = !file.Blob().IsEmpty; break;
                default: file.Skip(type); break;
            }
        }
        // Steam depot flags 0x40 and 0x200 represent directories and symbolic links.
        if (link || (flags & 0x200) != 0)
            throw new InvalidDataException("Steam 清单包含符号链接。");
        if ((flags & 0x40) != 0)
            return null;
        if (filename is null || size > long.MaxValue)
            throw new InvalidDataException("Steam 清单包含无效文件条目。");
        if (size == 0 && (digest is null || digest.Length == 0 || digest.All(value => value == 0)))
            digest = SHA1.HashData(Array.Empty<byte>());
        if (digest?.Length != 20)
            throw new InvalidDataException("Steam 清单文件缺少 SHA-1。");
        string[] parts = filename.Split(['\\', '/']);
        foreach (string part in parts)
        {
            if (part.Length == 0 || part is "." or ".." || part.TrimEnd('.', ' ') != part
                || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.Contains(':') || IsReserved(part))
                throw new InvalidDataException($"Steam 清单包含无效路径：{filename}");
        }
        return new DepotFile(Path.Combine(parts), (long)size, digest);
    }

    internal static string SafePath(string root, string relative)
    {
        string normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string path = Path.GetFullPath(relative, normalizedRoot);
        if (!path.StartsWith(Path.EndsInDirectorySeparator(normalizedRoot) ? normalizedRoot : normalizedRoot + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase) || StringComparer.OrdinalIgnoreCase.Equals(path, normalizedRoot))
            throw new InvalidDataException("文件路径不在预期目录中。");
        var current = path;
        while (!StringComparer.OrdinalIgnoreCase.Equals(current, normalizedRoot))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException($"发现意外目录联接或符号链接：{current}");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            current = Path.GetDirectoryName(current)!;
        }
        return path;
    }

    private static bool IsReserved(string part)
    {
        string token = part.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return token is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || (token.Length == 4 && (token.StartsWith("COM") || token.StartsWith("LPT"))
                && (char.IsAsciiDigit(token[3]) || token[3] is '¹' or '²' or '³'));
    }

    private ref struct Fields(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> remaining = bytes;

        internal readonly bool End => remaining.IsEmpty;

        internal uint ReadUInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

        internal ReadOnlySpan<byte> Section(uint magic)
        {
            if (ReadUInt32() != magic)
                throw new InvalidDataException("Steam 清单区段类型无效。");
            return Take(ReadUInt32());
        }

        internal bool Next(out int field, out int wireType)
        {
            field = wireType = 0;
            if (End) return false;
            ulong tag = Varint();
            if (tag < 8 || tag > uint.MaxValue)
                throw new InvalidDataException("Steam 清单字段编号无效。");
            field = (int)(tag >> 3);
            wireType = (int)(tag & 7);
            return true;
        }

        internal ulong Varint()
        {
            ulong result = 0;
            for (int shift = 0; shift < 64; shift += 7)
            {
                byte part = Take(1)[0];
                if (shift == 63 && part > 1)
                    break;
                result |= ((ulong)part & 0x7f) << shift;
                if (part < 0x80)
                    return result;
            }
            throw new InvalidDataException("Steam 清单包含无效数字。");
        }

        internal ReadOnlySpan<byte> Blob() => Take(Varint());

        internal void Skip(int type)
        {
            switch (type)
            {
                case 0: _ = Varint(); break;
                case 1: _ = Take(8); break;
                case 2: _ = Blob(); break;
                case 5: _ = Take(4); break;
                default: throw new InvalidDataException("Steam 清单包含不受支持的字段类型。");
            }
        }

        private ReadOnlySpan<byte> Take(ulong count)
        {
            if (count > (ulong)remaining.Length)
                throw new InvalidDataException("Steam 清单被截断。");
            var result = remaining[..(int)count];
            remaining = remaining[(int)count..];
            return result;
        }
    }
}
