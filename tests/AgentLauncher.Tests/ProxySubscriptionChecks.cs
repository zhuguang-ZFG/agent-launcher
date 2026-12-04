using System.Text;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class ProxySubscriptionChecks
{
    public static void Run(Action<string, Action> test)
    {
        test("E01 base64 multi-protocol URI list parses all supported schemes", () =>
        {
            var vmessPayload = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"v":"2","ps":"HK VMess","add":"hk.example.invalid","port":"443","id":"11111111-1111-1111-1111-111111111111","tls":"tls"}"""));
            var ssUserInfo = Convert.ToBase64String(Encoding.UTF8.GetBytes("aes-256-gcm:secret-pass")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var rawList = string.Join("\n",
                $"ss://{ssUserInfo}@ss.example.invalid:8388#SS-Node",
                $"vmess://{vmessPayload}",
                "vless://11111111-1111-1111-1111-111111111111@vless.example.invalid:443?security=tls&allowInsecure=1#VLESS-Node",
                "trojan://password@trojan.example.invalid:8443?allowInsecure=true#Trojan-Node",
                "hy2://auth@hy2.example.invalid:443?insecure=1#HY2-Node");

            var base64Sub = Convert.ToBase64String(Encoding.UTF8.GetBytes(rawList)).TrimEnd('=');
            var nodes = ProxySubscriptionParser.Parse(base64Sub);

            Require(nodes.Count == 5, $"expected 5 nodes, got {nodes.Count}");
            Require(nodes[0].Protocol == "ss" && nodes[0].Server == "ss.example.invalid" && nodes[0].Port == 8388 && nodes[0].Name == "SS-Node", "ss parsed");
            Require(nodes[1].Protocol == "vmess" && nodes[1].Server == "hk.example.invalid" && nodes[1].Port == 443 && nodes[1].Tls && nodes[1].Name == "HK VMess", "vmess parsed");
            Require(nodes[2].Protocol == "vless" && nodes[2].Server == "vless.example.invalid" && nodes[2].Port == 443 && nodes[2].Tls && nodes[2].SkipCertVerify, "vless parsed");
            Require(nodes[3].Protocol == "trojan" && nodes[3].Server == "trojan.example.invalid" && nodes[3].Port == 8443 && nodes[3].Tls && nodes[3].SkipCertVerify, "trojan parsed");
            Require(nodes[4].Protocol == "hysteria2" && nodes[4].Server == "hy2.example.invalid" && nodes[4].Port == 443 && nodes[4].Tls && nodes[4].SkipCertVerify, "hy2 parsed");
        });

        test("E02 clash mihomo yaml parses inline and multi-line proxies", () =>
        {
            const string yaml = """
                mixed-port: 7890
                proxies:
                  - { name: "Inline-SS", type: ss, server: inline.example.invalid, port: 8388, cipher: aes-128-gcm, password: pwd }
                  - name: "Multi-Trojan"
                    type: trojan
                    server: multi.example.invalid
                    port: 443
                    password: secret
                    skip-cert-verify: true
                  - name: "Multi-HY2"
                    type: hysteria2
                    server: hy2.example.invalid
                    port: 8443
                proxy-groups:
                  - name: Auto
                    type: select
                """;

            var nodes = ProxySubscriptionParser.Parse(yaml);
            Require(nodes.Count == 3, $"expected 3 yaml nodes, got {nodes.Count}");
            Require(nodes[0].Name == "Inline-SS" && nodes[0].Protocol == "ss" && nodes[0].Port == 8388, "inline ss");
            Require(nodes[1].Name == "Multi-Trojan" && nodes[1].Protocol == "trojan" && nodes[1].Tls && nodes[1].SkipCertVerify, "multiline trojan");
            Require(nodes[2].Name == "Multi-HY2" && nodes[2].Protocol == "hysteria2" && nodes[2].Port == 8443 && nodes[2].Tls, "multiline hy2");
        });

        test("E03 sing-box json outbounds parses valid proxy entries and skips non-proxy outbounds", () =>
        {
            const string json = """
                {
                  "outbounds": [
                    { "type": "direct", "tag": "direct" },
                    { "type": "vless", "tag": "SB-VLESS", "server": "sb.example.invalid", "server_port": 443, "tls": { "enabled": true, "insecure": false } },
                    { "type": "tuic", "tag": "SB-TUIC", "server": "tuic.example.invalid", "server_port": 8443, "tls": { "enabled": true, "insecure": true } },
                    { "type": "shadowsocks", "tag": "SB-SS", "server": "198.51.100.10", "server_port": 9000 }
                  ]
                }
                """;

            var nodes = ProxySubscriptionParser.Parse(json);
            Require(nodes.Count == 3, $"expected 3 sing-box nodes, got {nodes.Count}");
            Require(nodes[0].Name == "SB-VLESS" && nodes[0].Protocol == "vless" && nodes[0].Tls && !nodes[0].SkipCertVerify, "sing-box vless");
            Require(nodes[1].Name == "SB-TUIC" && nodes[1].Protocol == "tuic" && nodes[1].Tls && nodes[1].SkipCertVerify, "sing-box tuic");
            Require(nodes[2].Name == "SB-SS" && nodes[2].Protocol == "ss" && nodes[2].Server == "198.51.100.10" && nodes[2].Port == 9000, "sing-box ss");
        });

        test("E04 invalid port/host rejection and model copy/validate", () =>
        {
            Reject(() => new ProxyNode { Name = "bad-port", Protocol = "ss", Server = "127.0.0.1", Port = 0 }.Validate());
            Reject(() => new ProxyNode { Name = "bad-port-high", Protocol = "ss", Server = "127.0.0.1", Port = 65536 }.Validate());
            Reject(() => new ProxyNode { Name = "bad-host", Protocol = "ss", Server = "bad host/path", Port = 443 }.Validate());
            Reject(() => ProxySubscriptionParser.Parse("ss://invalid-only\nvless://bad@:0"));
            Reject(() => ProxySubscriptionParser.BuildLocalProxyEnvironment(0));
            Reject(() => ProxySubscriptionParser.BuildLocalProxyEnvironment(70000));

            var env = ProxySubscriptionParser.BuildLocalProxyEnvironment(7890);
            Require(env["HTTP_PROXY"] == "http://127.0.0.1:7890", "HTTP_PROXY");
            Require(env["HTTPS_PROXY"] == "http://127.0.0.1:7890", "HTTPS_PROXY");
            Require(env["ALL_PROXY"] == "http://127.0.0.1:7890", "ALL_PROXY");

            var profile = new ProxySubscriptionProfile
            {
                Name = "测试订阅",
                SourceUrl = "https://sub.example.invalid/api/v1/client/subscribe?token=abc",
                AutoUpdate = true,
                LastUpdatedUtc = DateTimeOffset.UtcNow,
                Nodes = [new ProxyNode { Name = "n1", Protocol = "trojan", Server = "a.example.invalid", Port = 443, Tls = true }]
            };
            profile.Validate();
            var copy = profile.Copy();
            copy.Nodes[0].Name = "mutated";
            Require(profile.Nodes[0].Name == "n1", "profile deep copy");
        });

        test("E05 detect proxy cores finds mihomo and sing-box in extra dirs", () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "AgentLauncher-proxy-cores-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var mihomoPath = Path.Combine(tempDir, "mihomo.exe");
                var singBoxPath = Path.Combine(tempDir, "sing-box.exe");
                File.WriteAllBytes(mihomoPath, []);
                File.WriteAllBytes(singBoxPath, []);

                var cores = ProxySubscriptionParser.DetectProxyCores([tempDir]);
                Require(cores.Any(c => c.CoreName == "mihomo" && string.Equals(c.ExecutablePath, mihomoPath, StringComparison.OrdinalIgnoreCase) && c.Available), "detected mihomo");
                Require(cores.Any(c => c.CoreName == "sing-box" && string.Equals(c.ExecutablePath, singBoxPath, StringComparison.OrdinalIgnoreCase) && c.Available), "detected sing-box");
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        });
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void Reject(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return;
        }
        throw new InvalidOperationException("Expected exception was not thrown.");
    }
}
