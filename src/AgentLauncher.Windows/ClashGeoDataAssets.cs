namespace AgentLauncher.Windows;

public static class ClashGeoDataAssets
{
    public static int CopyAvailable(string sourceDirectory, string targetDirectory)
    {
        if (!Directory.Exists(sourceDirectory)) return 0;
        if ((File.GetAttributes(sourceDirectory) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("地理资源目录不能是符号链接。");
        var count = 0;
        foreach (var name in new[] { "country.mmdb", "geoip.dat", "geosite.dat", "ASN.mmdb" })
        {
            var source = Path.Combine(sourceDirectory, name); if (!File.Exists(source)) continue;
            if (new FileInfo(source).Length > 256 * 1024 * 1024 || (File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("地理资源文件无效。");
            Directory.CreateDirectory(targetDirectory);
            if ((File.GetAttributes(targetDirectory) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("地理资源目标不能是符号链接。");
            var target = Path.Combine(targetDirectory, name);
            if (!File.Exists(target)) File.Copy(source, target);
            count++;
        }
        return count;
    }
}
