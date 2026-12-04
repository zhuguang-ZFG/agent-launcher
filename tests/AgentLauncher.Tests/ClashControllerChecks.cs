using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class ClashControllerChecks
{
    public static void Run(Action<string, Action> test, Action<bool, string> assert)
    {
        test("ClashStoreState save, load, and SetActiveProfile in isolated temp dir", () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "AgentLauncher-tests-clash-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var empty = ClashControllerService.LoadState(tempDir);
                assert(empty.Profiles.Count == 0, "fresh clash state should have 0 profiles");
                assert(empty.MixedPort == 7890, "default MixedPort should be 7890");
                assert(empty.ControllerPort == 9090, "default ControllerPort should be 9090");
                assert(empty.Mode == "rule", "default Mode should be rule");

                var p1Yaml = Path.Combine(tempDir, "p1.yaml");
                var p2Yaml = Path.Combine(tempDir, "p2.yaml");
                File.WriteAllText(p1Yaml, "proxies:\n  - { name: HK-1, type: ss, server: hk.example.invalid, port: 443, cipher: aes-256-gcm, password: pass }\n");
                File.WriteAllText(p2Yaml, "proxies:\n  - { name: JP-1, type: trojan, server: jp.example.invalid, port: 443, password: pass }\n  - { name: US-1, type: trojan, server: us.example.invalid, port: 443, password: pass }\n");

                var e1 = ClashControllerService.ImportLocalProfile("Airport-A", p1Yaml, tempDir);
                var e2 = ClashControllerService.ImportLocalProfile("Airport-B", p2Yaml, tempDir);
                assert(e1.NodeCount == 1 && e1.IsActive, "first imported profile should be active with 1 node");
                assert(e2.NodeCount == 2 && !e2.IsActive, "second imported profile should not be active initially");

                var switched = ClashControllerService.SetActiveProfile(e2.Id, tempDir);
                assert(switched.ActiveProfileId == e2.Id, "ActiveProfileId should update to e2");

                var reloaded = ClashControllerService.LoadState(tempDir);
                assert(reloaded.Profiles.Single(p => p.Id == e1.Id).IsActive == false, "e1 should become inactive");
                assert(reloaded.Profiles.Single(p => p.Id == e2.Id).IsActive == true, "e2 should become active");
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        });

        test("ClashControllerService ParseProxiesJson parses proxy groups and node delays", () =>
        {
            const string sampleJson = """
            {
              "proxies": {
                "PROXY": {
                  "name": "PROXY",
                  "type": "Selector",
                  "now": "HK-01",
                  "all": ["HK-01", "JP-02", "DIRECT"]
                },
                "HK-01": {
                  "name": "HK-01",
                  "type": "Shadowsocks",
                  "alive": true,
                  "history": [
                    { "time": "2026-12-04T00:00:00Z", "delay": 42 }
                  ]
                },
                "JP-02": {
                  "name": "JP-02",
                  "type": "Vmess",
                  "alive": false,
                  "history": [
                    { "time": "2026-12-04T00:00:00Z", "delay": 0 }
                  ]
                }
              }
            }
            """;

            var (groups, nodes) = ClashControllerService.ParseProxiesJson(sampleJson);
            assert(groups.Count == 1, $"expected 1 group, got {groups.Count}");
            assert(groups[0].Name == "PROXY" && groups[0].Type == "Selector" && groups[0].CurrentNode == "HK-01", "group metadata mismatch");
            assert(groups[0].AllNodes.SequenceEqual(["HK-01", "JP-02", "DIRECT"]), "group nodes mismatch");

            assert(nodes.Count == 2, $"expected 2 nodes, got {nodes.Count}");
            var hk = nodes.Single(n => n.Name == "HK-01");
            assert(hk.Alive && hk.DelayMs == 42, "HK-01 delay/alive mismatch");
            var jp = nodes.Single(n => n.Name == "JP-02");
            assert(!jp.Alive && jp.DelayMs is null, "JP-02 delay/alive mismatch");
        });

        test("ClashControllerService ParseConnectionsJson parses active connections and totals", () =>
        {
            const string connJson = """
            {
              "uploadTotal": 10240,
              "downloadTotal": 204800,
              "connections": [
                {
                  "id": "conn-1",
                  "upload": 512,
                  "download": 4096,
                  "rule": "MATCH",
                  "chains": ["PROXY", "HK-01"],
                  "metadata": {
                    "host": "github.com",
                    "destinationPort": "443",
                    "network": "tcp",
                    "type": "HTTP"
                  }
                }
              ]
            }
            """;
            var snap = ClashControllerService.ParseConnectionsJson(connJson);
            assert(snap.UploadTotalBytes == 10240 && snap.DownloadTotalBytes == 204800, "totals mismatch");
            assert(snap.Connections.Count == 1, "expected 1 connection");
            assert(snap.Connections[0].Host == "github.com:443", $"host mismatch: {snap.Connections[0].Host}");
            assert(snap.Connections[0].Chain == "PROXY -> HK-01", $"chain mismatch: {snap.Connections[0].Chain}");
        });
    }
}
