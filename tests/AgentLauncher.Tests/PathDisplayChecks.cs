using AgentLauncher.Core;

namespace AgentLauncher.Tests;

internal static class PathDisplayChecks
{
    public static void Run(Action<string, Action> Test)
    {
        void Assert(bool value, string message) { if (!value) throw new Exception(message); }
        Func<string, bool> Within(int length) => text => text.Length <= length;

        Test("UX path labels keep the root and project folder when the middle is elided", () =>
        {
            const string path = @"D:\Temp\User\AgentLauncher-tests-ui-7f6afff8f91d46ecb66a\项目\前端工作台";
            Assert(PathDisplay.Fit(path, Within(path.Length)) == path, "a fitting path is unchanged");
            var shortened = PathDisplay.Fit(path, Within(24));
            Assert(shortened.StartsWith(@"D:\", StringComparison.Ordinal) && shortened.EndsWith(@"\项目\前端工作台", StringComparison.Ordinal), shortened);
            Assert(shortened.Contains(PathDisplay.Ellipsis) && shortened.Length <= 24, shortened);
            var roomy = PathDisplay.Fit(path, Within(path.Length - 4));
            Assert(roomy == @"D:\…\AgentLauncher-tests-ui-7f6afff8f91d46ecb66a\项目\前端工作台", "trailing folders are kept before leading folders: " + roomy);
            var leading = PathDisplay.Fit(path, Within(30));
            Assert(leading == @"D:\Temp\User\…\项目\前端工作台", "leading folders fill the room left by the trailing folders: " + leading);
        });

        Test("UX path labels keep UNC shares, forward slashes and minimal folders", () =>
        {
            var unc = PathDisplay.Fit(@"\\server\share\team\agents\repo\leaf", Within(26));
            Assert(unc.StartsWith(@"\\server\share\", StringComparison.Ordinal) && unc.EndsWith(@"\leaf", StringComparison.Ordinal) && unc.Contains(PathDisplay.Ellipsis), unc);
            var slash = PathDisplay.Fit("/home/agent/projects/launcher/app", Within(18));
            Assert(slash.StartsWith("/", StringComparison.Ordinal) && slash.EndsWith("/app", StringComparison.Ordinal) && !slash.Contains('\\'), slash);
            Assert(PathDisplay.Fit(@"D:\一个很长的单层项目文件夹名称", Within(4)) == @"D:\一个很长的单层项目文件夹名称", "single folder stays for end trimming");
            Assert(PathDisplay.Fit(@"D:\a\b\leaf", Within(1)) == @"D:\…\leaf", "narrowest keeps the final folder");
            Assert(PathDisplay.Fit("", Within(0)) == "", "empty");
        });
    }
}
