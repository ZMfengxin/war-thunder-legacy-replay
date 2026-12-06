using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;
using WTReplay.Infrastructure;

namespace WTReplay.Desktop;

internal static class UsageNotice
{
    internal const string CurrentVersion = "2";
    private const string AcceptedVersionSetting = "usageNoticeAcceptedVersion";
    private static string DatabasePath => Path.Combine(App.DataDirectory, "library.db");

    internal const string Text = "本工具用于准备旧版客户端并播放旧版 .wrpl 录像。"
        + "这是独立的社区项目。请使用合法取得的客户端和录像，并遵守相应许可。"
        + "本工具按 PolyForm Noncommercial 1.0.0 提供。请按随附 LICENSE 的条款使用、修改和分发。"
        + "旧版客户端播放录像时，请按引导先断网。";

    internal static bool HasAcceptedCurrentVersion()
    {
        if (!File.Exists(DatabasePath)) return false;

        try { return IsAccepted(new LibraryRepository(DatabasePath).GetSetting(AcceptedVersionSetting), CurrentVersion, Text); }
        catch (Exception error) when (IsStorageError(error)) { return false; }
    }

    internal static void AcceptCurrentVersion() =>
        new LibraryRepository(DatabasePath).SetSetting(AcceptedVersionSetting, ContentVersion(CurrentVersion, Text));

    internal static bool IsAccepted(string? acceptedVersion, string version, string text)
    {
        string current = ContentVersion(version, text);
        return acceptedVersion == current;
    }

    internal static string ContentVersion(string version, string text)
    {
        string normalized = string.Concat(text.Where(character => !char.IsWhiteSpace(character)));
        return version + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }

    internal static bool IsStorageError(Exception error) =>
        error is IOException or UnauthorizedAccessException or SqliteException;
}
