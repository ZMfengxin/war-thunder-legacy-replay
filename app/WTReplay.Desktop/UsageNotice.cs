using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;
using WTReplay.Infrastructure;

namespace WTReplay.Desktop;

internal static class UsageNotice
{
    internal const string CurrentVersion = "5";
    private const string AcceptedVersionSetting = "usageNoticeAcceptedVersion";
    private static string DatabasePath => Path.Combine(App.DataDirectory, "library.db");

    internal static string Text { get; } = "本工具用于准备旧版客户端并播放旧版 .wrpl 录像。"
        + "这是独立的社区项目。请使用合法取得的客户端和录像，并遵守相应许可。"
        + "本工具按 PolyForm Noncommercial 1.0.0 提供，商业使用需另获授权。"
        + "旧版客户端播放录像时，请按引导先断网。\n\n"
        + "本程序随附 Microsoft Windows SDK 运行文件、Windows App SDK 和 .NET 运行时。勾选同意即表示你也同意下方的三份 Microsoft 条款。\n\n"
        + ReadRuntimeTerms("WindowsAppSdkTerms.txt") + "\n\n"
        + ReadRuntimeTerms("DotnetLibraryTerms.txt") + "\n\n"
        + ReadRuntimeTerms("WindowsSdkTerms.txt");

    private static string ReadRuntimeTerms(string resourceName)
    {
        using Stream stream = typeof(UsageNotice).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Runtime license resource is missing: {resourceName}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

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
