using System.Text.Json.Nodes;
using ServiceLib;
using ServiceLib.Common;
using V2FlashL.Diagnostics;

namespace V2FlashL.Tests;

public class DiagnosticsTests
{
    private static readonly (string Input, string Canary, string Marker)[] Canaries =
    [
        ("https://sub.canary.test/path?token=subscription-canary", "subscription-canary", "<url>"),
        ("vless://11111111-2222-4333-8444-555555555555@192.0.2.123:443", "11111111-2222-4333-8444-555555555555", "<url>"),
        ("ss://share-canary#Name with spaces and private fragment", "Name with spaces and private fragment", "<url>"),
        ("192.0.2.124", "192.0.2.124", "<ip>"),
        ("192.0.2.125:7443", "7443", "<ip>"),
        ("2001:db8::ca", "2001:db8::ca", "<ip>"),
        ("prefix 2001:db8:cafe::.", "2001:db8:cafe::", "<ip>"),
        ("prefix :: suffix", "::", "<ip>"),
        ("fe80::6%canary_eth0", "canary_eth0", "<ip>"),
        ("[fe80::db%canary_eth1]:8443", "8443", "<ip>"),
        ("server.canary.test", "server.canary.test", "<domain>"),
        ("canaryrouter:7444", "canaryrouter", "<endpoint>"),
        ("host=canarylocalrouter", "canarylocalrouter", "<redacted>"),
        ("aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee", "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee", "<uuid>"),
        ("aaaaaaaa-bbbb-7ccc-addd-eeeeeeeeeeee", "aaaaaaaa-bbbb-7ccc-addd-eeeeeeeeeeee", "<uuid>"),
        ("98765432-abcd-fede-0bad-abcdef987654", "98765432-abcd-fede-0bad-abcdef987654", "<uuid>"),
        ("00000000-0000-0000-0000-000000000000", "00000000-0000-0000-0000-000000000000", "<uuid>"),
        ("QUJDREVGR0hJSktMTU5PUFFSU1RVVldYWVo=", "QUJDREVGR0hJSktMTU5PUFFSU1RVVldYWVo", "<key>"),
        ("Az09-Aa_BbCcDdEeFf0123456-Zz", "Az09-Aa_BbCcDdEeFf0123456-Zz", "<key>"),
        ("eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJjYW5hcnkifQ.signature_canary", "signature_canary", "<key>"),
        ("shortId=6a", "6a", "<redacted>"),
        ("password=two canary words", "two canary words", "<redacted>"),
        ("""{"password": "abc\"quoted canary", "shortId": "8b", "status": true}""", "quoted canary", "<redacted>"),
        ("""{"shortId": "8b"}""", "8b", "<redacted>"),
        ("""{"publicKey": "pubcanary"}""", "pubcanary", "<redacted>"),
        ("""{"privateKey": "privcanary"}""", "privcanary", "<redacted>"),
        ("""{"auth": "authcanary"}""", "authcanary", "<redacted>"),
        ("""{"sni": "snicanary"}""", "snicanary", "<redacted>"),
        ("""{"host": "hostcanary"}""", "hostcanary", "<redacted>"),
        ("""{"endpoint": "endpointcanary"}""", "endpointcanary", "<redacted>"),
        ("""{"user": "usercanary"}""", "usercanary", "<redacted>"),
        ("""{"username": "namecanary"}""", "namecanary", "<redacted>"),
        ("""{"pass": "passcanary"}""", "passcanary", "<redacted>"),
        (@"\\canary-server\share\folder with canary name\prefs.txt", "folder with canary name", "<path>"),
        (@"C:\Users\CanaryAlice\Application Data\prefs.txt", "CanaryAlice", "<path>"),
        (@"D:\CanaryFolder\prefs.txt", "CanaryFolder", "<path>"),
        ("/root/canaryroot/config.txt", "canaryroot", "<path>"),
        ("/tmp/canarytmp/session.txt", "canarytmp", "<path>"),
        ("/Users/MacCanary/config.txt", "MacCanary", "<path>"),
        ("/home/LinuxCanary/config.txt", "LinuxCanary", "<path>"),
        ("canary-email@example.test", "canary-email", "<email>")
    ];

    [Test]
    public async Task SanitizerRedactsCanariesAndIndependentCheckDetectsTheOriginals()
    {
        foreach (var (input, canary, marker) in Canaries)
        {
            await Assert.That(DiagnosticSanitizer.ContainsSensitiveData(input)).IsTrue().Because(input);
            var result = DiagnosticSanitizer.Sanitize($"{input}\nsafe status line");
            await Assert.That(result.Text).DoesNotContain(canary).Because(input);
            await Assert.That(result.Text).Contains(marker).Because(input);
            await Assert.That(result.Text).Contains("safe status line");
            await Assert.That(DiagnosticSanitizer.ContainsSensitiveData(result.Text)).IsFalse();
        }
    }

    [Test]
    public async Task SanitizerKeepsPlainNumbersAndDropsResidualSuspiciousLines()
    {
        const string safe = "Retries: 1\nMTU: 9000\nPort count: 10808";
        const string residual = "unstructured@canary"; // Not an email matching the redaction regex.
        var result = DiagnosticSanitizer.Sanitize($"{safe}\n{residual}");

        await Assert.That(result.Text).IsEqualTo(safe.Replace("\n", Environment.NewLine));
        await Assert.That(result.RemovedLineCount).IsEqualTo(1);
        await Assert.That(result.IpCount).IsEqualTo(0);
        await Assert.That(DiagnosticSanitizer.ContainsSensitiveData(safe)).IsFalse();
        await Assert.That(DiagnosticSanitizer.ContainsSensitiveData(residual)).IsTrue();
    }

    [Test]
    public async Task ExportWritesUniqueAllowlistFilesWithoutCanariesFromLogsOrConfigs()
    {
        const string logMarker = "ordinary raw log marker that no sanitizer would remove";
        const string configMarker = "ordinary profile field that never belongs in the report";
        var ownedFiles = new List<string>();
        // Never install test fixtures into the user's LocalAppData, or overwrite an existing config.
        await Assert.That(Utils.StartupPath()).IsEqualTo(AppDomain.CurrentDomain.BaseDirectory);
        try
        {
            var logPath = Utils.GetLogPath($"test-raw-log-{Guid.NewGuid():N}.txt");
            var inputs = string.Join('\n', Canaries.Select(x => x.Input));
            await WriteFixtureAsync(logPath, $"{logMarker}\n{inputs}", ownedFiles);

            var fixture = new JsonObject
            {
                ["inbounds"] = new JsonArray(new JsonObject { ["protocol"] = "SOCKS", ["tag"] = configMarker }),
                ["outbounds"] = new JsonArray(new JsonObject { ["protocol"] = "VLESS", ["settings"] = inputs },
                    new JsonObject { ["protocol"] = configMarker }, new JsonObject { ["protocol"] = 42 }),
                ["routing"] = new JsonObject { ["rules"] = new JsonArray(JsonValue.Create(configMarker)) },
                ["dns"] = new JsonObject { ["servers"] = new JsonArray(JsonValue.Create(configMarker)) }
            };
            await WriteFixtureAsync(Utils.GetBinConfigPath(Global.CoreConfigFileName), fixture.ToJsonString(), ownedFiles);
            // The pre-core config is YAML despite the legacy .json file name.
            await WriteFixtureAsync(Utils.GetBinConfigPath(Global.CorePreConfigFileName),
                "mode: rule\nsecret: \"canary-controller-secret\"\nproxies: []\nrules:\n  - 'MATCH,DIRECT'\n", ownedFiles);

            var results = await Task.WhenAll(DiagnosticLogService.ExportAsync(), DiagnosticLogService.ExportAsync());
            ownedFiles.AddRange(results.Select(result => result.Data).OfType<string>());
            await Assert.That(results[0].Data).IsNotEqualTo(results[1].Data);
            foreach (var result in results)
            {
                await Assert.That(result.Success).IsTrue().Because(result.Msg ?? "export failed");
                await Assert.That(result.Data).IsTypeOf<string>();
                var path = (string)result.Data!;
                await Assert.That(Path.GetFileName(path)).Matches(@"^v2flashl-diag-[0-9]{8}-[0-9]{6}-[0-9a-f]{8}\.txt$");
                var text = await File.ReadAllTextAsync(path);
                await Assert.That(text).Contains("Сырые журналы приложения не включены.");
                await Assert.That(text).Contains("[settings allowlist]");
                await Assert.That(text).Contains("TunEnable:");
                await Assert.That(text).Contains("TunStack:");
                await Assert.That(text).Contains("KillSwitch:");
                await Assert.That(text).Contains("XrayPresent:");
                await Assert.That(text).Contains("[Config]");
                await Assert.That(text).Contains("[ConfigPre]");
                await Assert.That(text).Contains("YamlParsed: True");
                await Assert.That(text).Contains("Bytes:");
                await Assert.That(text).Contains("TopLevelSections:");
                await Assert.That(text).DoesNotContain("canary-controller-secret");
                await Assert.That(text).Contains("InboundCount: 1");
                await Assert.That(text).Contains("InboundProtocols: socks");
                await Assert.That(text).Contains("OutboundCount: 3");
                await Assert.That(text).Contains("OutboundProtocols: vless");
                await Assert.That(text).Contains("RoutingRuleCount: 1");
                await Assert.That(text).Contains("DnsServerCount: 1");
                await Assert.That(text).Contains("[redaction counters]");
                await Assert.That(text).Contains("OmittedProtocols: 2");
                await Assert.That(text).DoesNotContain("[recent sanitized application log]");
                await Assert.That(text).DoesNotContain(logMarker);
                await Assert.That(text).DoesNotContain(configMarker);
                foreach (var (input, canary, _) in Canaries)
                {
                    // Very short values can coincidentally occur in version/year/count fields. Assert
                    // against the associated key/value pair for these in the report instead.
                    await Assert.That(text).DoesNotContain(canary.Length <= 2 || canary.All(char.IsAsciiDigit) ? input : canary);
                }
                await Assert.That(DiagnosticSanitizer.ContainsSensitiveData(text)).IsFalse();
            }
        }
        finally
        {
            foreach (var path in ownedFiles)
            {
                File.Delete(path);
            }
        }
    }

    private static async Task WriteFixtureAsync(string path, string content, ICollection<string> ownedFiles)
    {
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
        ownedFiles.Add(path);
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(content);
    }
}
