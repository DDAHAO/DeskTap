using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using DeskTap.Server;
using DeskTap.Server.Auth;
using DeskTap.Server.HttpApi;
using Xunit;

namespace DeskTap.Tests;

/// <summary>
/// 多 Agent 集成测试（规格 §13 的 Windows 侧可自动化部分）。
///
/// 现场说明（必须如实区分）：这里是**同一台物理电脑上的 3 个逻辑独立 Agent 实例**，
/// 各自拥有独立数据目录（独立 machineId、独立自签证书、独立授权设备库、独立恢复记录）
/// 与独立端口，用于验证网络、身份认证与调度隔离；
/// 它们共享同一块物理显示器与同一个桌面会话，因此**不**在此断言跨实例的亮度/窗口互不干扰——
/// 那需要 3 台真实电脑，见 docs/MULTI_DEVICE_ACCEPTANCE.md 的硬件验收项。
/// </summary>
[Collection("Integration")]
public class MultiAgentIntegrationTests : IDisposable
{
    private const string PhoneA = "11111111-aaaa-bbbb-cccc-000000000001";
    private const string PhoneB = "11111111-aaaa-bbbb-cccc-000000000002";

    private readonly List<Agent> _agents = new();
    private readonly List<string> _dirs = new();

    public MultiAgentIntegrationTests()
    {
        for (var i = 0; i < 3; i++) Spawn();
    }

    private Agent Spawn()
    {
        var dir = Path.Combine(Path.GetTempPath(), "DeskTap.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Environment.SetEnvironmentVariable("DESKTAP_DATA_DIR", dir);
        Core.Logging.Log.Init(Path.Combine(dir, "logs"));
        var port = 48400 + _agents.Count * 7 + Random.Shared.Next(5);
        Core.State.JsonFile.Save(Path.Combine(dir, "settings.json"),
            new DeskTap.Core.Settings.AppSettings { Port = port });
        var host = new DeskTapHost(new AutoApproveUi()) { };
        host.Start();
        Assert.True(string.IsNullOrEmpty(host.StartError), host.StartError);
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert is not null &&
                Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256))
                    .ToLowerInvariant() == host.Certs.FingerprintHex,
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri($"https://127.0.0.1:{port}"),
            Timeout = TimeSpan.FromSeconds(10),
        };
        var agent = new Agent(dir, port, host, http);
        _agents.Add(agent);
        _dirs.Add(dir);
        return agent;
    }

    public void Dispose()
    {
        foreach (var a in _agents)
        {
            a.Http.Dispose();
            a.Host.Dispose();
        }
        Environment.SetEnvironmentVariable("DESKTAP_DATA_DIR", null);
        foreach (var dir in _dirs)
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private sealed record Agent(string Dir, int Port, DeskTapHost Host, HttpClient Http)
    {
        public string? ApiKey;
    }

    private static async Task<string> PairAsync(Agent agent, string deviceId, string deviceName)
    {
        var offer = agent.Host.CreatePairingOffer();
        var body = ProtocolJson.Serialize(new PairCompleteRequest(offer.Token, deviceId, deviceName));
        var content = new StringContent(body, Encoding.UTF8);
        content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("application/json");
        var resp = await agent.Http.PostAsync("/api/v1/pair/complete", content);
        Assert.True(resp.IsSuccessStatusCode, $"配对失败 {deviceId} → agent:{resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
        var text = await resp.Content.ReadAsStringAsync();
        var doc = System.Text.Json.JsonDocument.Parse(text);
        var apiKey = doc.RootElement.GetProperty("data").GetProperty("api_key").GetString();
        Assert.False(string.IsNullOrEmpty(apiKey));
        agent.ApiKey = apiKey!;
        return apiKey!;
    }

    /// <summary>与 protocol/PROTOCOL.md 及 Android Signer 完全一致的认证头</summary>
    private static string SignedHeader(string apiKey, string deviceId, byte[] body)
    {
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var sig = AuthService.ComputeSignature(apiKey, deviceId, ts, nonce, body);
        return $"DeskTap {deviceId}:{ts}:{nonce}:{sig}";
    }

    private static async Task<HttpResponseMessage> GetAsync(Agent agent, string deviceId, string path)
    {
        var body = Array.Empty<byte>();
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.TryAddWithoutValidation("Authorization", SignedHeader(agent.ApiKey!, deviceId, body));
        return await agent.Http.SendAsync(req);
    }

    // ============ 稳定实例身份 ============

    [Fact]
    public async Task ThreeAgents_HaveIndependentStableIdentities()
    {
        var ids = _agents.Select(a => a.Host.Identity.MachineId).ToList();
        Assert.Equal(3, ids.Distinct().Count());
        Assert.DoesNotContain(ids, string.IsNullOrWhiteSpace);

        var fps = _agents.Select(a => a.Host.Certs.FingerprintHex).ToList();
        Assert.Equal(3, fps.Distinct().Count());
        foreach (var fp in fps) Assert.Equal(64, fp.Length);

        // 身份不得由 IP 或主机名派生：三台都在同一台电脑上，机器名相同，ID 仍互不相同
        var names = _agents.Select(a => a.Host.Identity.MachineName).ToList();
        Assert.All(names, n => Assert.Equal(names[0], n));
        Assert.Equal(3, ids.Distinct().Count());

        foreach (var a in _agents)
        {
            var resp = await a.Http.GetAsync("/api/v1/pair/cert-fp");
            var text = await resp.Content.ReadAsStringAsync();
            Assert.Contains(ids[_agents.IndexOf(a)], text);
            // 配对前即可拿到主机名与版本（多电脑同名时的辨识依据）
            Assert.Contains("hostname", text);
            Assert.Contains("agent_version", text);
        }
    }

    [Fact]
    public async Task CustomDeviceName_ChangesLabelWithoutChangingIdentity()
    {
        var a = _agents[0];
        var before = a.Host.Identity.MachineId;
        Assert.Equal(a.Host.Identity.MachineName, a.Host.DisplayName); // 未设置时用主机名

        a.Host.Settings.Update(s => s.DeviceName = "主力工作站", a.Dir);
        Assert.Equal("主力工作站", a.Host.DisplayName);
        Assert.Equal(before, a.Host.Identity.MachineId); // 身份不变

        var status = a.Host.BuildStatus();
        Assert.Equal("主力工作站", status.PcName);
        Assert.Equal(a.Host.Identity.MachineName, status.Hostname);

        await PairAsync(a, PhoneA, "手机1");
        var resp = await GetAsync(a, PhoneA, "/api/v1/status");
        Assert.True(resp.IsSuccessStatusCode);
        // JSON 转义非 ASCII，必须解析后再断言（而不是子串匹配）
        using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal("主力工作站", data.GetProperty("pc_name").GetString());
        Assert.Equal(a.Host.Identity.MachineName, data.GetProperty("hostname").GetString());
        Assert.Equal(before, data.GetProperty("pc_id").GetString());
    }

    // ============ 认证与凭据隔离 ============

    [Fact]
    public async Task Credentials_AreNotInterchangeableAcrossAgents()
    {
        var keyA = await PairAsync(_agents[0], PhoneA, "手机1");
        var keyB = await PairAsync(_agents[1], PhoneB, "手机2");
        Assert.NotEqual(keyA, keyB);

        // 用 A 的凭据请求 B：必须被拒绝（不存在跨电脑凭据复用）
        var wrong = await GetAsync(_agents[1], PhoneA, "/api/v1/status");
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Contains("UNAUTHORIZED", await wrong.Content.ReadAsStringAsync());

        // 正确配对仍然可用
        var okA = await GetAsync(_agents[0], PhoneA, "/api/v1/status");
        var okB = await GetAsync(_agents[1], PhoneB, "/api/v1/status");
        Assert.True(okA.IsSuccessStatusCode);
        Assert.True(okB.IsSuccessStatusCode);
    }

    [Fact]
    public async Task RevokeOnOneAgent_DoesNotAffectOthers()
    {
        await PairAsync(_agents[0], PhoneA, "手机1");
        await PairAsync(_agents[1], PhoneA, "手机1");   // 同一台手机同时配对两台电脑
        await PairAsync(_agents[2], PhoneA, "手机1");

        Assert.True(_agents[0].Host.Devices.Revoke(PhoneA));

        var revoked = await GetAsync(_agents[0], PhoneA, "/api/v1/status");
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
        Assert.Contains("DEVICE_REVOKED", await revoked.Content.ReadAsStringAsync());

        foreach (var other in new[] { _agents[1], _agents[2] })
        {
            var stillOk = await GetAsync(other, PhoneA, "/api/v1/status");
            Assert.True(stillOk.IsSuccessStatusCode,
                "一台电脑撤销授权不得影响其他电脑的连接（规格 §8）");
        }
    }

    [Fact]
    public async Task SamePhonePairedToThreeAgents_KeepsThreeDistinctKeys()
    {
        var k1 = await PairAsync(_agents[0], PhoneA, "手机1");
        var k2 = await PairAsync(_agents[1], PhoneA, "手机1");
        var k3 = await PairAsync(_agents[2], PhoneA, "手机1");
        Assert.Equal(3, new[] { k1, k2, k3 }.Distinct().Count());

        // 新增电脑不得覆盖已配对电脑的凭据
        Assert.True((await GetAsync(_agents[0], PhoneA, "/api/v1/status")).IsSuccessStatusCode);
        Assert.Equal(k1, _agents[0].Host.Devices.GetApiKey(PhoneA));

        // 删除其中一台的授权记录，其余两台仍然可用
        _agents[1].Host.Devices.Revoke(PhoneA);
        Assert.True((await GetAsync(_agents[0], PhoneA, "/api/v1/status")).IsSuccessStatusCode);
        Assert.True((await GetAsync(_agents[2], PhoneA, "/api/v1/status")).IsSuccessStatusCode);
        Assert.False((await GetAsync(_agents[1], PhoneA, "/api/v1/status")).IsSuccessStatusCode);
    }

    // ============ 并发与调度 ============

    [Fact]
    public async Task ThreeAgents_AnswerConcurrentStatusRequestsIndependently()
    {
        foreach (var a in _agents) await PairAsync(a, PhoneA, "手机1");

        var tasks = Enumerable.Range(0, 3)
            .SelectMany(i => new[] { GetAsync(_agents[i], PhoneA, "/api/v1/status") })
            .Concat(Enumerable.Range(0, 3).Select(i => GetAsync(_agents[i], PhoneA, "/api/v1/status")))
            .ToList();
        var responses = await Task.WhenAll(tasks);

        Assert.All(responses, r => Assert.True(r.IsSuccessStatusCode,
            $"并发状态下所有 Agent 都必须可服务: {r.StatusCode}"));

        var bodies = await Task.WhenAll(responses.Select(async r => await r.Content.ReadAsStringAsync()));
        // 每个 Agent 报告自己的 machineId，绝不串台
        foreach (var a in _agents)
            Assert.Contains(bodies, b => b.Contains(a.Host.Identity.MachineId));
    }

    [Fact]
    public async Task CertMismatch_IsRejectedPerAgent_AndDoesNotUnlockOthers()
    {
        var a = _agents[0];
        await PairAsync(a, PhoneA, "手机1");

        // 用另一台 Agent 的证书指纹去访问 A：握手必须失败（pin 不匹配）
        using var strict = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert is not null &&
                Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256))
                    .ToLowerInvariant() == _agents[1].Host.Certs.FingerprintHex,
        })
        { BaseAddress = new Uri($"https://127.0.0.1:{a.Port}") };

        await Assert.ThrowsAnyAsync<HttpRequestException>(async () => await strict.GetAsync("/api/v1/status"));

        // 其他 Agent 的正常连接不受影响
        var b = _agents[1];
        await PairAsync(b, PhoneA, "手机1");
        Assert.True((await GetAsync(b, PhoneA, "/api/v1/status")).IsSuccessStatusCode);
    }

    // ============ 待恢复状态归属 ============

    [Fact]
    public async Task RestoreRecords_ArePerAgentFiles_NotShared()
    {
        foreach (var a in _agents) await PairAsync(a, PhoneA, "手机1");

        // 只有第 0 台写入了待恢复亮度快照
        var snapDir = Path.Combine(_agents[0].Dir, "brightness-snapshot.json");
        Core.State.JsonFile.Save(snapDir, new Core.Brightness.BrightnessSnapshot
        {
            Values = { new Core.Brightness.SnapshotValue("MON\\X", 55, "edid:X") },
        });

        var withPending = _agents[0].Host.BuildStatus();
        Assert.True(withPending.PendingRestore.Brightness);
        foreach (var other in new[] { _agents[1], _agents[2] })
        {
            var s = other.Host.BuildStatus();
            Assert.False(s.PendingRestore.Brightness,
                "另一台 Agent 不得看到别人的待恢复记录（手机端也不得互相覆盖）");
        }
        Assert.False(File.Exists(Path.Combine(_agents[1].Dir, "brightness-snapshot.json")));
    }
}
