using System.Security.Cryptography;

namespace AgentLauncher.Windows;

internal enum GatewayLedgerScope { Token, SharedUser, Day }

// An operator's confirmation applies to one durable ledger publication and local accounting day.
public sealed class GatewayLedgerReview
{
    public DateOnly Date { get; }
    private readonly string path;
    private readonly GatewayLedgerFileRevision? revision;
    private readonly GatewayLedgerScope scope;
    private readonly Guid subjectId;

    internal GatewayLedgerReview(string path, DateOnly date, GatewayLedgerFileRevision? revision, GatewayLedgerScope scope, Guid subjectId = default)
    {
        this.path = path;
        this.revision = revision;
        this.scope = scope;
        this.subjectId = subjectId;
        Date = date;
    }

    internal void RequireCurrent(string? path, DateOnly date, GatewayLedgerFileRevision? revision, GatewayLedgerScope scope, Guid subjectId = default)
    {
        if (date != Date)
            throw new InvalidDataException("本地账本日期已变化，未保存。请取消并重新打开核对窗口。");
        if (scope != this.scope || subjectId != this.subjectId)
            throw new InvalidDataException("核对对象不一致，未保存。请取消并重新打开核对窗口。");
        if (!string.Equals(this.path, path, StringComparison.OrdinalIgnoreCase) || this.revision != revision)
            throw new InvalidDataException("账本在核对期间已变化，未保存。请取消并重新打开核对窗口。");
    }
}

internal readonly record struct GatewayLedgerFileRevision(uint Volume, uint IndexHigh, uint IndexLow, int CreatedHigh, int CreatedLow, string Digest)
{
    internal static GatewayLedgerFileRevision Capture(FileStream stream)
    {
        Native.Check(Native.GetFileInformationByHandle(stream.SafeFileHandle, out var info));
        var digest = Convert.ToHexString(SHA256.HashData(stream));
        stream.Position = 0;
        return new(info.Volume, info.IndexHigh, info.IndexLow, info.Created.dwHighDateTime, info.Created.dwLowDateTime, digest);
    }
}
