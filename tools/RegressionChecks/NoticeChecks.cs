global using System;
global using System.IO;
global using System.Linq;
using WTReplay.Desktop;
using WTReplay.Infrastructure;

namespace WTReplay.Desktop
{
    internal static class App
    {
        internal static string DataDirectory => Path.Combine(Environment.GetEnvironmentVariable("WTREPLAY_NOTICE_CHECK_ROOT")!, "data");
    }

    internal static class NoticeChecks
    {
        private static void Main()
        {
            static void Require(bool condition, string name)
            {
                if (!condition) throw new InvalidOperationException(name);
                Console.WriteLine("PASS " + name);
            }

            string text = UsageNotice.Text;
            string version = UsageNotice.CurrentVersion;
            string recorded = UsageNotice.ContentVersion(version, text);
            Require(text.Contains("MICROSOFT WINDOWS APP SDK", StringComparison.Ordinal)
                && text.Contains("BINDING ARBITRATION AND CLASS ACTION WAIVER", StringComparison.Ordinal), "the Windows App SDK terms accompany the acceptance text");
            Require(text.Contains("MICROSOFT .NET LIBRARY", StringComparison.Ordinal)
                && text.Contains("ADDITIONAL LICENSING REQUIREMENTS", StringComparison.Ordinal), "the .NET Library terms accompany the acceptance text");
            Require(text.Contains("MICROSOFT WINDOWS SOFTWARE DEVELOPMENT KIT (SDK)", StringComparison.Ordinal)
                && text.Contains("Distributable Code", StringComparison.Ordinal), "the bundled Windows SDK terms accompany the acceptance text");
            Require(!UsageNotice.HasAcceptedCurrentVersion(), "first launch needs consent");
            Require(!UsageNotice.IsAccepted("1", version, text), "the older version-only record requires confirmation");
            Require(UsageNotice.IsAccepted(recorded, version, text), "the current content keeps its consent");
            Require(UsageNotice.IsAccepted(recorded, version, "\n  " + text.Replace("。", "。\n  ") + "\t"),
                "line wrapping and whitespace preserve consent");
            Require(!UsageNotice.IsAccepted(recorded, version, text + "软件用途有更新。"),
                "a content change invalidates consent even if the manual version was not updated");
            Require(!UsageNotice.IsAccepted("1", version, text + "软件用途有更新。"),
                "a version-only record cannot accept changed text");
            Require(!UsageNotice.IsAccepted(recorded, version + "-next", text), "an explicit revision requires fresh consent");
            Require(!UsageNotice.IsAccepted(null, version, text) && !UsageNotice.IsAccepted("unknown", version, text),
                "missing or unknown consent requires confirmation");

            UsageNotice.AcceptCurrentVersion();
            var repository = new LibraryRepository(Path.Combine(App.DataDirectory, "library.db"));
            Require(repository.GetSetting("usageNoticeAcceptedVersion") == recorded
                && UsageNotice.HasAcceptedCurrentVersion(), "acceptance saves version and content together");
            repository.SetSetting("usageNoticeAcceptedVersion", "1");
            Require(!UsageNotice.HasAcceptedCurrentVersion(), "an older library asks for confirmation of the public notice");
        }
    }
}
