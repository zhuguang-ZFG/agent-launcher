using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using AgentLauncher.Core;

namespace AgentLauncher.App;

internal sealed partial class ApiHubWindow
{
    private readonly TextBlock accountDetailTitle = Text("选择一个账号", 15);
    private readonly TextBox accountDetailAddress = DetailValue("账号站点地址");
    private readonly TextBlock accountDetailIdentity = Text("", 12);
    private readonly TextBlock accountDetailResult = Text("", 13);
    private readonly TextBlock accountDetailNext = Text("添加站点，然后在浏览器中完成登录。", 12);
    private readonly TextBlock accountListSummary = Text("", 12);
    private readonly TextBlock gatewayTestResult = Text("选择协议和模型别名，确认后发送一次测试请求。", 12);
    private readonly Expander gatewayTestDrawer = new() { Header = "最近一次网关测试", Margin = new(0, 0, 0, 8) };

    private static TextBox DetailValue(string name)
    {
        var value = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new(0), Padding = new(0), MinHeight = 0, MaxHeight = 80, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new(0, 0, 0, 12) };
        value.SetResourceReference(BackgroundProperty, "Surface"); value.SetResourceReference(ForegroundProperty, "Muted");
        AutomationProperties.SetName(value, name);
        return value;
    }

    private static Border DetailPanel(string title, params UIElement[] elements)
    {
        var stack = new StackPanel { Margin = new(12) };
        var heading = Text(title, 12); heading.FontWeight = FontWeights.SemiBold;
        heading.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); stack.Children.Add(heading);
        foreach (var element in elements) stack.Children.Add(element);
        var panel = new Border { Child = new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }, BorderThickness = new(1), CornerRadius = new(4), Tag = heading };
        panel.SetResourceReference(Border.BackgroundProperty, "Surface"); panel.SetResourceReference(Border.BorderBrushProperty, "Line");
        return panel;
    }

    // Keep the table tall; details move into an expandable drawer when a side pane would squeeze it.
    private static Grid ListDetailWorkspace(UIElement list, UIElement details)
    {
        var layout = new Grid();
        layout.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new() { Width = new(256) });
        layout.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var wideDetails = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch, Margin = new(12, 0, 0, 0) };
        Grid.SetColumn(wideDetails, 1);
        var drawer = new Expander { Header = "所选项详情", HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch, Margin = new(0, 8, 0, 0), MaxHeight = 220 };
        Grid.SetRow(drawer, 1);
        AutomationProperties.SetName(drawer, "所选项详情");
        layout.Children.Add(list); layout.Children.Add(wideDetails); layout.Children.Add(drawer);
        bool? previousNarrow = null;
        void Adapt()
        {
            var narrow = layout.ActualWidth < 780;
            if (previousNarrow == narrow) return;
            previousNarrow = narrow;
            layout.ColumnDefinitions[1].Width = new(narrow ? 0 : 256);
            drawer.Content = null; wideDetails.Content = null;
            drawer.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
            wideDetails.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
            if (narrow) { drawer.Content = details; drawer.IsExpanded = false; }
            else wideDetails.Content = details;
            if (details is Border { Tag: TextBlock heading } panel)
            {
                panel.BorderThickness = new(narrow ? 0 : 1);
                heading.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
            }
        }
        layout.SizeChanged += (_, _) => Adapt(); layout.Loaded += (_, _) => Adapt();
        return layout;
    }

    private static Border StatusStrip(params (string Label, TextBlock Value, TextBlock Note, string Brush)[] values)
    {
        var row = new WrapPanel();
        foreach (var (label, value, note, brush) in values)
        {
            var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(0, 3, 20, 3), ToolTip = note };
            var caption = new TextBlock { Text = label, Margin = new(0, 0, 6, 0), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            caption.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            value.FontSize = 12; value.FontWeight = FontWeights.SemiBold; value.Margin = new(0); value.VerticalAlignment = VerticalAlignment.Center;
            value.SetResourceReference(TextBlock.ForegroundProperty, brush);
            item.Children.Add(caption); item.Children.Add(value); row.Children.Add(item);
        }
        var strip = new Border { Child = row, Padding = new(0, 0, 0, 8), Margin = new(0, 0, 0, 8), BorderThickness = new(0, 0, 0, 1) };
        strip.SetResourceReference(Border.BorderBrushProperty, "Line");
        return strip;
    }

    private void RefreshAccountDetails()
    {
        accountListSummary.Text = $"显示 {accounts.Items.Count} / {session.State.Accounts.Count} 个账号";
        if (accounts.SelectedItem is not HubAccount selected)
        {
            accountDetailTitle.Text = "没有选中的账号"; accountDetailAddress.Text = ""; accountDetailIdentity.Text = ""; accountDetailResult.Text = "";
            accountDetailNext.Text = session.State.Accounts.Count == 0 ? "添加站点，然后在浏览器中完成登录。" : "调整搜索或筛选条件，再选择一个账号。";
            return;
        }
        accountDetailTitle.Text = selected.Name; accountDetailAddress.Text = selected.BaseUrl;
        accountDetailIdentity.Text = $"登录身份：{(selected.UserName.Length == 0 ? "尚未确认" : selected.UserName)}\n站点类型：{selected.Family}\n批量签到：{(selected.Enabled ? "参与" : "已暂停")}";
        accountDetailResult.Text = $"{selected.LastStatus}\n{(selected.LastCheckedAt is { } time ? "最近检查 " + time.ToLocalTime().ToString("MM-dd HH:mm") : "尚无检查记录")}";
        accountDetailNext.Text = selected.UserId.Length == 0 ? "下一步：浏览器登录 → 确认登录身份。" : "可签到所选账号，或切换到「已有网关」查看模型与令牌。";
    }

    private async Task TestLocalGatewayAsync()
    {
        var form = CreateGatewayTestForm(out var sendConfirmed);
        if (form.ShowDialog() == true) await sendConfirmed();
    }

    internal FormWindow CreateGatewayTestForm(out Func<Task> sendConfirmed)
    {
        if (!session.IsRunning) throw new InvalidOperationException("请先启动本机聚合网关，再测试路由。");
        var routes = session.State.LocalGateway.Upstreams.Where(upstream => upstream.Enabled)
            .SelectMany(upstream => upstream.Models.Keys.Select(model => (upstream.Protocol, Model: model)))
            .Distinct().ToArray();
        if (routes.Length == 0) throw new InvalidOperationException("请先为已启用上游配置模型别名。");
        var selected = upstreams.SelectedItem is UpstreamRow row ? session.State.LocalGateway.Upstreams.FirstOrDefault(upstream => upstream.Id == row.Id && upstream.Enabled) : null;
        var initial = selected is not null && selected.Models.Count > 0 ? (selected.Protocol, Model: selected.Models.Keys.First()) : routes[0];
        var routeChoices = routes.Select((route, index) => (index.ToString(), $"{ProtocolLabel(route.Protocol)} · {route.Model}")).ToArray();
        var initialIndex = Array.IndexOf(routes, initial);
        var form = new FormWindow(this, "测试本机网关路由",
            [("route", "请求协议 / 模型别名", Math.Max(0, initialIndex).ToString(), false)],
            $"请求将发送到本机网关 127.0.0.1:{session.State.LocalGateway.Port}，再按当前路由策略选择上游。\n内容为“Reply with OK only.”，最多 24 个输出 Token；这会产生真实请求与可能的费用。\n确认后可在页面中取消等待，但上游仍可能执行并计费。结果保留在本机聚合页。\n测试按协议和别名路由，选中上游仅用于预选目标。",
            choices: new() { ["route"] = routeChoices }, applyLabel: "发送一次测试");
        (string Protocol, string Model)? confirmedRoute = null;
        var submitted = false;
        form.ApplyAsync = draft =>
        {
            if (confirmedRoute is not null) throw new InvalidOperationException("本次测试已经确认，请查看页面结果。");
            if (!int.TryParse(draft.ReadValue("route"), out var index) || index < 0 || index >= routes.Length) throw new InvalidDataException("请选择有效的测试路由。");
            var route = routes[index];
            if (!session.IsRunning || !session.State.LocalGateway.Upstreams.Any(upstream => upstream.Enabled && upstream.Protocol == route.Protocol && upstream.Models.ContainsKey(route.Model)))
                throw new InvalidOperationException("网关或模型路由已变化，请重新选择测试目标。");
            confirmedRoute = route;
            return Task.FromResult(true);
        };
        // Sending starts after the modal closes, so the page's existing cancel action stays reachable.
        sendConfirmed = async () =>
        {
            if (confirmedRoute is not { } route) throw new InvalidOperationException("请先确认测试协议和模型。");
            if (submitted) throw new InvalidOperationException("本次请求已经提交。请查看结果后，重新打开测试窗口。");
            Token.ThrowIfCancellationRequested();
            if (!session.IsRunning || !session.State.LocalGateway.Upstreams.Any(upstream => upstream.Enabled && upstream.Protocol == route.Protocol && upstream.Models.ContainsKey(route.Model)))
                throw new InvalidOperationException("网关或模型路由已变化，请重新选择测试目标。");
            submitted = true;
            await SendGatewayTestAsync(route.Protocol, route.Model);
        };
        return form;
    }

    private static string ProtocolLabel(string protocol) => protocol switch { "anthropic" => "Anthropic Messages", "gemini" => "Gemini GenerateContent", _ => "OpenAI Chat" };

    internal static string BuildPowerShellTestCommand(string uri, string key, string protocol, string payload)
    {
        static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
        return $"Invoke-RestMethod -Method Post -Uri {Quote(uri)} -Headers @{{ Authorization = {Quote("Bearer " + key)}"
            + (protocol == "anthropic" ? "; 'anthropic-version' = '2023-06-01'" : "")
            + " } -ContentType 'application/json' -Body " + Quote(payload);
    }

    internal static HttpRequestMessage BuildGatewayTestRequest(int port, string key, string protocol, string model)
    {
        var endpoint = protocol switch
        {
            "openai" => "/v1/chat/completions",
            "anthropic" => "/v1/messages",
            "gemini" => "/v1beta/models/" + Uri.EscapeDataString(model) + ":generateContent",
            _ => throw new InvalidDataException("不支持的测试协议。")
        };
        var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}{endpoint}");
        request.Headers.Authorization = new("Bearer", key);
        if (protocol == "anthropic") request.Headers.Add("anthropic-version", "2023-06-01");
        object payload = protocol == "gemini"
            ? new { contents = new[] { new { role = "user", parts = new[] { new { text = "Reply with OK only." } } } }, generationConfig = new { maxOutputTokens = 24 } }
            : new { model, max_tokens = 24, messages = new[] { new { role = "user", content = "Reply with OK only." } } };
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        return request;
    }

    private async Task SendGatewayTestAsync(string protocol, string model)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        gatewayTestDrawer.IsExpanded = true;
        gatewayTestResult.Text = $"正在测试 {ProtocolLabel(protocol)} · {model}…";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(25), MaxResponseContentBufferSize = 1024 * 1024 };
            using var request = BuildGatewayTestRequest(session.State.LocalGateway.Port, session.Store.Unprotect(session.State.LocalGateway.EncryptedAccessKey), protocol, model);
            // The bounded read and timeout cover the body, so completion means more than receiving headers.
            using var response = await http.SendAsync(request, Token);
            var body = await response.Content.ReadAsStringAsync(Token);
            sw.Stop();
            var errorCode = SafeGatewayErrorCode(body, protocol, out var validResponse);
            var success = response.IsSuccessStatusCode && validResponse && errorCode.Length == 0;
            gatewayTestResult.Text = $"{ProtocolLabel(protocol)} · {model}\nHTTP {(int)response.StatusCode} · {sw.ElapsedMilliseconds} ms · {(success ? "已完成" : !validResponse ? "响应格式异常" : "未成功")}{(errorCode.Length == 0 ? "" : " · " + errorCode)}\n请求已记录，可在「用量日志」核对上游和 Token。";
            status.Text = success ? "网关测试完成，详情见本机聚合页。" : "网关测试未成功，详情见本机聚合页。";
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException)
        {
            sw.Stop();
            var outcome = Token.IsCancellationRequested ? "已取消等待" : "未确认完成";
            gatewayTestResult.Text = $"{ProtocolLabel(protocol)} · {model}\n{sw.ElapsedMilliseconds} ms · {outcome}。上游仍可能执行并计费；请核对用量日志后再决定是否重新测试。";
            status.Text = $"测试{outcome}；没有自动重发。";
        }
        finally { RefreshLocalDiagnostics(); }
    }

    private static string SafeGatewayErrorCode(string body, string protocol, out bool validResponse)
    {
        validResponse = false;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return "invalid_response";
            validResponse = true;
            if (!document.RootElement.TryGetProperty("error", out var error)) return "";
            if (error.ValueKind != JsonValueKind.Object) { validResponse = false; return "invalid_response"; }
            var property = protocol == "anthropic" ? "message" : "code";
            if (error.TryGetProperty(property, out var code) && code.ValueKind == JsonValueKind.String)
            {
                var value = code.GetString() ?? "";
                // The gateway emits bounded codes. Never display arbitrary upstream messages or credentials.
                if (value.Length is > 0 and <= 80 && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-')
                    && KnownGatewayErrorCodes.Contains(value)) return value;
            }
            return "gateway_error";
        }
        catch (JsonException) { }
        return "invalid_response";
    }

    private static readonly HashSet<string> KnownGatewayErrorCodes = new(StringComparer.Ordinal)
    {
        "budget_price_missing", "budget_exceeded", "budget_accounting_unknown", "accounting_unknown", "budget_ledger_unavailable",
        "gateway_busy", "upstream_unavailable", "request_timeout", "upstream_error", "unsupported_upstream_response",
        "upstream_response_too_large", "invalid_upstream_json", "invalid_api_key", "unknown_endpoint", "unknown_model",
        "invalid_json_body", "model_required", "invalid_anthropic_version", "request_too_large"
    };
}
