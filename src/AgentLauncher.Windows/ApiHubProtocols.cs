using System.Globalization;
using System.Text.Json;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

// Protocol shapes are independently implemented from the pinned public contracts
// listed in docs/superpowers/specs/2026-12-03-api-hub-design.md.
internal static class ApiHubProtocols
{
    internal sealed record CheckStatus(string Protocol, string StatusPath, string WritePath, bool Enabled, bool Checked, string? Body = null, string? PeriodKey = null, DateTimeOffset? ValidFrom = null, DateTimeOffset? ValidUntil = null);
    internal sealed record Award(bool Already, string? Reward);

    internal static HubIdentity Identity(ApiHubResponse response, string family)
    {
        var sub = IsSub(family);
        var data = Data(response, sub);
        var id = Id(data, "id");
        var name = Text(data, "username");
        if (name.Length == 0 && sub) name = Text(data, "email");
        if (name.Length == 0) throw Invalid();
        bool admin;
        string summary;
        decimal? primaryQuota = null;
        decimal? usedQuota = null;
        if (sub)
        {
            var role = Text(data, "role");
            if (role is not ("admin" or "user")) throw Invalid();
            admin = role == "admin";
            if (TryNumber(data, "balance", out var balance)) primaryQuota = balance;
            summary = "余额 " + NumberText(data, "balance");
        }
        else
        {
            if (!TryNumber(data, "role", out var role) || role < 0) throw Invalid();
            admin = role >= 10;
            if (TryNumber(data, "quota", out var quota)) primaryQuota = quota;
            if (TryNumber(data, "used_quota", out var used)) usedQuota = used;
            summary = "剩余额度 " + NumberText(data, "quota") + " · 已用额度 " + NumberText(data, "used_quota");
        }
        return new(id, name, family, admin, summary, primaryQuota, usedQuota);
    }

    internal static CheckStatus NewStatus(ApiHubResponse response)
    {
        var data = Data(response, false);
        var enabled = Bool(data, "enabled");
        if (!enabled) return new("new-api", "/api/user/checkin", "/api/user/checkin", false, false);
        Bounds(data, "min_quota", "max_quota");
        var stats = Object(data, "stats");
        var checkedToday = Bool(stats, "checked_in_today");
        if (!TryNumber(stats, "checkin_count", out var count) || count < 0 || !TryNumber(stats, "total_checkins", out var total) || total < 0
            || !TryNumber(stats, "total_quota", out var quota) || quota < 0 || !TryProperty(stats, "records", out var records) || records.ValueKind != JsonValueKind.Array) throw Invalid();
        return new("new-api", "/api/user/checkin", "/api/user/checkin", true, checkedToday);
    }

    internal static bool VeloeraEnabled(ApiHubResponse response) => Bool(Data(response, false), "check_in_enabled");
    internal static CheckStatus VeloeraStatus(ApiHubResponse response) => new("veloera", "/api/user/check_in_status", "/api/user/check_in", true, !Bool(Data(response, false), "can_check_in"));

    internal static CheckStatus ProStatus(ApiHubResponse response)
    {
        if (response.StatusCode != 200) ThrowResponse(response);
        var data = Data(response, true);
        Bounds(data, "reward_min", "reward_max");
        if (TryProperty(data, "reward_amount", out _) && !TryNumber(data, "reward_amount", out _)) throw Invalid();
        return new("sub2api-pro", "/api/v1/redeem/checkin/status", "/api/v1/redeem/checkin", Bool(data, "enabled"), Bool(data, "checked_in_today"));
    }

    internal static string UserStatusPath()
    {
        var zone = TimeZoneInfo.Local.Id;
        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(zone, out var iana)) zone = iana;
        return "/api/v1/user/checkin/status?timezone=" + Uri.EscapeDataString(zone);
    }

    internal static CheckStatus UserStatus(ApiHubResponse response)
    {
        var data = Data(response, true);
        var enabled = Bool(data, "enabled");
        var completionFields = new[] { "checked_in_today", "today_checked_in", "checked_in", "claimed_today", "free_claimed" };
        if (completionFields.Count(field => TryProperty(data, field, out _)) != 1) throw Invalid();
        if (TryProperty(data, "today_checked_in", out _))
        {
            if (!TryProperty(data, "recent_records", out var records) || records.ValueKind != JsonValueKind.Array) throw Invalid();
            return new("sub2api-genius", UserStatusPath(), "/api/v1/user/checkin", enabled, Bool(data, "today_checked_in"));
        }
        // Clawhud and FreeAPI share a path and boolean. Require Clawhud's own
        // calendar plus totals, and reject the sibling history fingerprint.
        if (!TryProperty(data, "checked_in_today", out _) || TryProperty(data, "recent", out _) || !ValidDay(Text(data, "today"))
            || Text(data, "timezone").Length == 0 || !TryNumber(data, "total_count", out var count) || count < 0
            || !TryNumber(data, "total_amount", out var amount) || amount < 0) throw Invalid();
        return new("sub2api-clawhud", UserStatusPath(), "/api/v1/user/checkin", enabled, Bool(data, "checked_in_today"));
    }

    internal static CheckStatus XiaobaiStatus(ApiHubResponse response)
    {
        var data = SidecarData(response);
        return new("xiaobai", "/checkin/api/status", "/checkin/api/checkin", Bool(Object(data, "config"), "enabled"), Bool(data, "signedToday"), "{}");
    }

    internal static CheckStatus ChatflowsStatus(ApiHubResponse response, DateTimeOffset now)
    {
        var data = ChatflowsData(response);
        var canCheck = Bool(data, "can_checkin");
        var period = Text(data, "period_key");
        if (!DateOnly.TryParseExact(period, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            || !DateTimeOffset.TryParse(Text(data, "next_reset_at"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var reset)
            || !TryNumber(data, "balance", out var balance) || balance < 0) throw Invalid();
        var start = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.FromHours(8));
        if (reset != start.AddDays(1) || now < start || now >= reset) throw Invalid();
        if (!TryProperty(data, "checked_in_at", out var checkedAt) || checkedAt.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) throw Invalid();
        if (!canCheck && (!DateTimeOffset.TryParse(checkedAt.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var completed)
            || completed < start || completed >= reset || completed > now.AddMinutes(1))) throw Invalid();
        return new("sub2api-chatflows", "/api/checkin/status", "/api/checkin", true, !canCheck, PeriodKey: period, ValidFrom: start, ValidUntil: reset);
    }

    private static JsonElement ChatflowsData(ApiHubResponse response)
    {
        ThrowResponse(response);
        var root = Parse(response.Body);
        if (!TryNumber(root, "code", out var code)) throw Invalid();
        if (code == 401) throw new HubProtocolException(HubCheckInState.LoginRequired);
        if (code == 403) throw new HubProtocolException(HubCheckInState.VerificationRequired);
        if (code != 0 || !TryProperty(root, "data", out var data) || data.ValueKind != JsonValueKind.Object) throw Invalid();
        return data;
    }

    internal static Award Mutation(ApiHubResponse response, string protocol)
    {
        if (protocol == "sub2api-chatflows" && response.StatusCode is 200 or 409)
        {
            var root = Parse(response.Body);
            if (TryNumber(root, "code", out var code) && code == 409) return new(true, null);
            if (response.StatusCode == 409) throw Invalid();
        }
        if (protocol == "sub2api-pro" && response.StatusCode is 403 or 409)
        {
            var root = Parse(response.Body);
            if (!TryNumber(root, "code", out var code) || code != response.StatusCode || !TryProperty(root, "message", out var message) || message.ValueKind != JsonValueKind.String) throw Invalid();
            var reason = Text(root, "reason");
            if (response.StatusCode == 409 && reason == "DAILY_CHECKIN_ALREADY_DONE") return new(true, null);
            if (response.StatusCode == 403 && reason == "DAILY_CHECKIN_DISABLED") throw new HubProtocolException(HubCheckInState.Disabled);
            ThrowResponse(response);
        }
        if (protocol == "sub2api-clawhud" && response.StatusCode == 409)
        {
            var root = Parse(response.Body);
            if (Text(root, "reason") == "CHECKIN_ALREADY_DONE") return new(true, null);
            ThrowResponse(response);
        }
        if (protocol is "new-api" or "veloera" && response.StatusCode is >= 200 and < 300 && !response.VerificationChallenge && !response.SecurityDenied)
        {
            var root = Parse(response.Body);
            if (TryProperty(root, "success", out var flag) && flag.ValueKind == JsonValueKind.False && IsAlreadyCheckedMessage(Text(root, "message")))
                return new(true, null);
        }
        var data = protocol == "xiaobai" ? SidecarData(response) : protocol == "sub2api-chatflows" ? ChatflowsData(response) : Data(response, IsSub(protocol));
        string reward;
        switch (protocol)
        {
            case "sub2api-chatflows": reward = Amount(data, "amount", false) + " credit"; break;
            case "new-api":
                if (!ValidDay(Text(data, "checkin_date"))) throw Invalid();
                reward = Amount(data, "quota_awarded");
                break;
            case "veloera": reward = Amount(data, "quota"); break;
            case "sub2api-pro":
                reward = Amount(data, "reward_amount", false);
                if (!TryNumber(data, "new_balance", out _) || !TryProperty(data, "message", out var message) || message.ValueKind != JsonValueKind.String
                    || !DateTimeOffset.TryParse(Text(data, "checked_in_at"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _)) throw Invalid();
                break;
            case "sub2api-genius":
                if (!Bool(data, "new_reward")) return new(true, null);
                reward = Amount(data, "reward_amount", false);
                break;
            case "sub2api-clawhud":
                if (!Bool(data, "checked_in_today")) throw Invalid();
                reward = Amount(data, "today_amount", false);
                break;
            case "xiaobai":
                if (Bool(data, "alreadyChecked")) return new(true, null);
                reward = Amount(Object(data, "record"), "reward_amount");
                break;
            default: throw Invalid();
        }
        return new(false, reward);
    }

    internal static JsonElement Data(ApiHubResponse response, bool sub)
    {
        ThrowResponse(response);
        var root = Parse(response.Body);
        EnsureSuccess(root, sub);
        if (!TryProperty(root, "data", out var data)) throw Invalid();
        return data;
    }

    internal static void Success(ApiHubResponse response, bool sub)
    {
        ThrowResponse(response);
        EnsureSuccess(Parse(response.Body), sub);
    }

    internal static void EnsureSuccess(JsonElement root, bool sub)
    {
        if (sub)
        {
            if (!TryNumber(root, "code", out var code) || !TryProperty(root, "message", out var message) || message.ValueKind != JsonValueKind.String) throw Invalid();
            if (code == 401) throw new HubProtocolException(HubCheckInState.LoginRequired);
            if (code == 403) throw new HubProtocolException(HubCheckInState.VerificationRequired);
            if (code != 0) throw new HubProtocolException(HubCheckInState.Failed);
        }
        else if (!Bool(root, "success"))
        {
            var message = Text(root, "message");
            if (message is "Check-in feature is not enabled" or "签到功能未启用" or "未开启签到功能") throw new HubProtocolException(HubCheckInState.Disabled);
            if (message.Contains("turnstile", StringComparison.OrdinalIgnoreCase)
                || message.Contains("verify you are human", StringComparison.OrdinalIgnoreCase)
                || message.Contains("人机验证", StringComparison.Ordinal)
                || message.Contains("验证码", StringComparison.Ordinal))
                throw new HubProtocolException(HubCheckInState.VerificationRequired);
            throw new HubProtocolException(HubCheckInState.Failed);
        }
    }

    private static JsonElement SidecarData(ApiHubResponse response)
    {
        ThrowResponse(response);
        var root = Parse(response.Body);
        if (!Bool(root, "ok")) throw new HubProtocolException(HubCheckInState.Failed);
        return Object(root, "data");
    }

    internal static bool IsSub(string family) => family.StartsWith("sub2api", StringComparison.Ordinal) || family == "xiaobai";
    internal static bool IsAbsent(ApiHubResponse response) =>
        !response.VerificationChallenge && !response.SecurityDenied &&
        (response.StatusCode is 404 or 405 || response.StatusCode == 200 && response.Body.TrimStart().StartsWith('<'));
    internal static void ThrowResponse(ApiHubResponse response)
    {
        if (response.VerificationChallenge || response.SecurityDenied) throw new HubProtocolException(HubCheckInState.VerificationRequired);
        if (response.StatusCode == 401) throw new HubProtocolException(HubCheckInState.LoginRequired);
        if (response.StatusCode is 403 or 428) throw new HubProtocolException(HubCheckInState.VerificationRequired);
        if (response.StatusCode is 404 or 405) throw new HubProtocolException(HubCheckInState.Unsupported, true);
        if (response.StatusCode is < 200 or >= 300) throw new HubProtocolException(HubCheckInState.Failed);
    }
    private static bool IsAlreadyCheckedMessage(string message) =>
        message.Contains("已签到", StringComparison.Ordinal) ||
        message.Contains("已经签到", StringComparison.Ordinal) ||
        message.Contains("重复签到", StringComparison.Ordinal) ||
        message.Contains("already checked", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("already signed", StringComparison.OrdinalIgnoreCase);

    internal static JsonElement Parse(string body)
    {
        if (body.Length > 4 * 1024 * 1024) throw Invalid();
        try
        {
            using var document = JsonDocument.Parse(body, new() { MaxDepth = 32 });
            RejectDuplicateKeys(document.RootElement);
            return document.RootElement.Clone();
        }
        catch (JsonException) { throw Invalid(); }
    }

    private static void RejectDuplicateKeys(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject()) { if (!names.Add(property.Name)) throw Invalid(); RejectDuplicateKeys(property.Value); }
        }
        else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) RejectDuplicateKeys(item);
    }

    internal static bool TryProperty(JsonElement data, string name, out JsonElement value)
    {
        value = default;
        return data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out value);
    }
    internal static JsonElement Object(JsonElement data, string name) => TryProperty(data, name, out var value) && value.ValueKind == JsonValueKind.Object ? value : throw Invalid();
    internal static bool Bool(JsonElement data, string name) => TryProperty(data, name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : throw Invalid();
    internal static string Text(JsonElement data, string name, int limit = 200) => TryProperty(data, name, out var value) && value.ValueKind == JsonValueKind.String ? Clean(value.GetString()!, limit) : "";
    internal static string Clean(string text, int limit = 200) => new(text.Where(character => !char.IsControl(character)).Take(limit).ToArray());
    internal static bool TryNumber(JsonElement data, string name, out decimal number)
    {
        number = 0;
        return TryProperty(data, name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out number);
    }
    internal static string NumberText(JsonElement data, string name) => TryNumber(data, name, out var number) ? number.ToString(CultureInfo.InvariantCulture) : "未提供";
    internal static string Id(JsonElement data, string name)
    {
        if (!TryProperty(data, name, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var id) || id <= 0) throw Invalid();
        return id.ToString(CultureInfo.InvariantCulture);
    }
    private static void Bounds(JsonElement data, string min, string max)
    {
        if (!TryNumber(data, min, out var minimum) || !TryNumber(data, max, out var maximum) || minimum < 0 || maximum < minimum) throw Invalid();
    }
    private static string Amount(JsonElement data, string name, bool strings = true)
    {
        if (TryNumber(data, name, out var amount) && amount >= 0) return amount.ToString(CultureInfo.InvariantCulture);
        var text = Text(data, name, 80);
        if (strings && text.Length != 0 && text.All(character => char.IsAsciiDigit(character) || character == '.')
            && decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount) && amount >= 0) return amount.ToString(CultureInfo.InvariantCulture);
        throw Invalid();
    }
    private static bool ValidDay(string value) => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    internal static HubProtocolException Invalid() => new(HubCheckInState.Unsupported);
}

internal sealed class HubProtocolException(HubCheckInState state, bool absent = false) : IOException(MessageFor(state))
{
    internal HubCheckInState State { get; } = state;
    internal bool Absent { get; } = absent;
    internal static string MessageFor(HubCheckInState state) => state switch
    {
        HubCheckInState.LoginRequired => "登录已失效或账号身份发生变化，请在浏览器登录并重新确认账号。",
        HubCheckInState.VerificationRequired => "站点要求验证或当前账号权限不足，请打开原站处理。",
        HubCheckInState.Disabled => "签到功能未启用。",
        HubCheckInState.Unsupported => "站点接口或响应格式尚未支持，请打开原站处理。",
        HubCheckInState.Uncertain => "请求已发出，结果待确认；请刷新或打开原站检查，避免重复提交。",
        HubCheckInState.Cancelled => "已取消，未提交签到。",
        _ => "站点请求失败，请检查登录状态或打开原站。"
    };
}
