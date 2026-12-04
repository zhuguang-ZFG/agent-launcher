namespace AgentLauncher.Core;

public sealed record ListeningPortInfo(
    string Protocol,
    string LocalAddress,
    int Port,
    int ProcessId,
    string ProcessName = "");

public enum DoctorCheckStatus
{
    Ok,
    Warning,
    Missing
}

public sealed record DoctorCheckItem(
    string Name,
    string Category,
    DoctorCheckStatus Status,
    string Detail,
    string Suggestion = "");

public sealed class ProjectEnvEntry
{
    public string Key { get; set; } = "";
    public string EncryptedValue { get; set; } = "";
    public bool IsSecret { get; set; } = true;

    public ProjectEnvEntry Copy() => (ProjectEnvEntry)MemberwiseClone();

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Key) || Key.Length > 256 || Key != Key.Trim()
            || Key.Contains('=') || Key.Any(char.IsControl))
        {
            throw new InvalidDataException("环境变量名称无效，不能包含等号、控制字符或首尾空白。");
        }

        if (EncryptedValue is null || EncryptedValue.Length > 32768)
        {
            throw new InvalidDataException($"环境变量 {Key} 的值无效或超出长度限制。");
        }
    }
}

public sealed class ProjectEnvProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ProjectPath { get; set; } = "";
    public List<ProjectEnvEntry> Entries { get; set; } = [];

    public ProjectEnvProfile Copy() => new()
    {
        Id = Id,
        ProjectPath = ProjectPath,
        Entries = Entries.Select(item => item.Copy()).ToList()
    };

    public void Validate()
    {
        if (Id == Guid.Empty || string.IsNullOrWhiteSpace(ProjectPath) || ProjectPath.Length > 1024 || ProjectPath.Any(char.IsControl))
        {
            throw new InvalidDataException("项目环境配置缺少有效身份或项目路径无效。");
        }

        if (Entries is null || Entries.Count > 256 || Entries.Any(item => item is null))
        {
            throw new InvalidDataException("项目环境变量列表无效或超出数量上限。");
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in Entries)
        {
            entry.Validate();
            if (!seen.Add(entry.Key))
            {
                throw new InvalidDataException($"项目环境变量存在重复键名：{entry.Key}。");
            }
        }
    }
}
