using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kitecue.Core;

namespace Kitecue.Providers;

// Kitecue is a local UI for the official Google agent. Google owns sign-in, state and model choice.
public static class AntigravityPlan
{
    public static string Executable => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe");
    public static bool Installed => File.Exists(Executable);

    private const string Restrictions = """
        {"toolPermission":"strict","agentMode":"plan","allowNonWorkspaceAccess":false,"permissions":{"deny":["command(*)","read_file(*)","write_file(*)","read_url(*)","execute_url(*)","mcp(*)"]}}
        """;

    private static async Task<(int Code, string Output)> RunAsync(string[] args, string? prompt, CancellationToken ct)
    {
        if (!Installed) throw new InvalidOperationException("Install Antigravity CLI from Google for this Windows account.");
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kitecue", "AgentWorkspace");
        Directory.CreateDirectory(folder);
        var info = new ProcessStartInfo(Executable)
        {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false)
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        foreach (var key in new[] { "GEMINI_API_KEY", "GOOGLE_API_KEY", "GOOGLE_APPLICATION_CREDENTIALS", "OPENAI_API_KEY", "OPENROUTER_API_KEY", "AWS_BEARER_TOKEN_BEDROCK" })
            info.Environment.Remove(key);
        ct.ThrowIfCancellationRequested();
        using var p = Process.Start(info) ?? throw new InvalidOperationException("Could not open Antigravity CLI.");
        using var cancel = ct.Register(() => { try { if (!p.HasExited) p.Kill(true); } catch { } });
        var output = p.StandardOutput.ReadToEndAsync(ct);
        var drain = p.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
        try
        {
            if (prompt != null)
            {
                string input = JsonSerializer.Serialize(new { @event = "user", message = new { content = prompt } });
                await p.StandardInput.WriteLineAsync(input.AsMemory(), ct);
            }
            p.StandardInput.Close();
            await p.WaitForExitAsync(ct);
            await drain;
            return (p.ExitCode, await output);
        }
        finally { try { if (!p.HasExited) p.Kill(true); } catch { } }
    }

    public static async Task<bool> SignedInAsync(CancellationToken ct) =>
        (await RunAsync(["login", "--status"], null, ct)).Code == 0;

    public static async Task SignInAsync(CancellationToken ct)
    {
        if (await SignedInAsync(ct)) return;
        if ((await RunAsync(["login"], null, ct)).Code != 0 || !await SignedInAsync(ct))
            throw new InvalidOperationException("Google sign-in was not completed. Retry in Antigravity, then reconnect.");
    }

    public static async Task<List<PlanModel>> ModelsAsync(CancellationToken ct)
    {
        var result = await RunAsync(["models"], null, ct);
        if (result.Code != 0) throw new InvalidOperationException("Sign in to Antigravity first, then refresh.");
        return result.Output.Split('\n', StringSplitOptions.TrimEntries)
            .Select(x => x.Split('\t', StringSplitOptions.TrimEntries))
            .Where(x => x.Length >= 2 && x[0].StartsWith("gemini-", StringComparison.Ordinal) &&
                !x[0].Contains("orchestrator") && x[0].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_'))
            .Select(x => new PlanModel(x[0], x[1])).ToList();
    }

    public static async Task<string> AskAsync(string model, string text, CancellationToken ct)
    {
        if (!model.StartsWith("gemini-") || !model.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_'))
            throw new InvalidOperationException("Choose a Gemini model first.");
        var result = await RunAsync(["--no-server", "--model", model, "--disable-slash-commands",
            "--settings", Restrictions, "--input-format", "stream-json", "--output-format", "stream-json"],
            "Answer this question briefly as text only. Do not use tools, access files or perform actions.\n" + text, ct);
        return ReadReply(result.Output);
    }

    internal static string ReadReply(string output)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.TrimStart().StartsWith('{')) continue;
            using var doc = JsonDocument.Parse(line);
            var e = doc.RootElement;
            if (!e.TryGetProperty("event", out var name) || name.GetString() != "result") continue;
            var r = e.GetProperty("result");
            if (r.GetProperty("status").GetString() == "SUCCESS" && r.TryGetProperty("response", out var reply)
                && reply.GetString() is { Length: > 0 } text) return text.Trim();
        }
        throw new InvalidOperationException("Antigravity didn’t return an answer. Check Google sign-in and model quota, then try again.");
    }
}

/// <summary>
/// IModelProvider wrapper for the unmodified official Google Antigravity CLI runtime.
/// Retains strict permission denial (no filesystem, terminal, web, or credential tools)
/// and honestly reports Q&A-only capability rather than bypassing Google's agent runtime
/// or loosening security restrictions.
/// </summary>
public sealed class AntigravityProvider : IModelProvider
{
    public const string DesktopControlLimitation =
        "Google Antigravity CLI owns its own agent tool loop and does not expose a raw stateless tool-calling API. " +
        "To keep filesystem, terminal, and web capabilities strictly restricted, Kitecue retains Antigravity in verified Q&A (CHAT) mode. " +
        "Use ChatGPT subscription, OpenRouter, or Amazon Bedrock Mantle for AI desktop control.";

    private readonly CapabilityStore? _capabilities;
    private readonly IClock _clock;

    public AntigravityProvider(CapabilityStore? capabilities = null, IClock? clock = null)
    {
        _capabilities = capabilities;
        _clock = clock ?? new SystemClock();
    }

    public string ProviderId => "gemini";
    public string DisplayName => "Google Antigravity Subscription";

    public async Task<IReadOnlyList<ProviderModelInfo>> ListModelsAsync(CancellationToken cancellationToken)
    {
        var list = await AntigravityPlan.ModelsAsync(cancellationToken).ConfigureAwait(false);
        return list.Select(m => new ProviderModelInfo(m.Id, m.Label, ["text"], ["text"], [])).ToList();
    }

    public async Task<CapabilityProbeResult> ProbeCapabilityAsync(string modelId, ModelRole role, CancellationToken cancellationToken)
    {
        if (!AntigravityPlan.Installed)
            return new CapabilityProbeResult(role, CapabilityStatus.Unavailable, "Antigravity CLI is not installed.", 0);

        if (role == ModelRole.Chat)
        {
            var res = await CapabilityProber.RunProbeAsync(this, modelId, ModelRole.Chat, _clock, cancellationToken).ConfigureAwait(false);
            SaveCache(modelId, role, res);
            return res;
        }

        // Honest reporting: do not remove permission restrictions or repurpose as raw inference API.
        var unavailable = new CapabilityProbeResult(role, CapabilityStatus.Unavailable, DesktopControlLimitation, 0, modelId, "agy-cli");
        SaveCache(modelId, role, unavailable);
        return unavailable;
    }

    public async IAsyncEnumerable<ProviderStreamEvent> StreamTurnAsync(
        ProviderTurnRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (request.Tools is { Count: > 0 })
        {
            yield return new ProviderStreamEvent("error", ErrorCode: "unsupported_feature", ErrorMessage: DesktopControlLimitation, EffectiveRoute: "agy-cli");
            yield break;
        }

        string prompt = request.Messages.LastOrDefault(m => m.Role == "user")?.Text ?? "";
        string? reply = null;
        string? err = null;
        try
        {
            reply = await AntigravityPlan.AskAsync(request.ModelId, prompt, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            err = ex.Message;
        }

        if (err is not null)
        {
            yield return new ProviderStreamEvent("error", ErrorCode: "provider_error", ErrorMessage: err, EffectiveRoute: "agy-cli");
            yield break;
        }

        yield return new ProviderStreamEvent("text", TextDelta: reply ?? "", EffectiveModel: request.ModelId, EffectiveRoute: "agy-cli");
        yield return new ProviderStreamEvent("done", EffectiveModel: request.ModelId, EffectiveRoute: "agy-cli");
    }

    private void SaveCache(string modelId, ModelRole role, CapabilityProbeResult res)
    {
        if (_capabilities is null) return;
        var key = new CapabilityCacheKey(ProviderId, "agy-local", "global", modelId, "agy-cli", "v1");
        _capabilities.SetRoleStatus(key, role, res.Status, "agy-cli", modelId,
            res.Status == CapabilityStatus.VerifiedForRole ? null : res.Message, _clock.UtcNow);
    }
}

/// <summary>
/// Narrowly scoped loopback-only (127.0.0.1) JSON-RPC 2.0 MCP server with per-session Bearer auth
/// for exposing only authorized Kitecue desktop tools to compatible MCP/ACP clients without
/// exposing filesystem, shell, web, or credential capabilities.
/// </summary>
public sealed class KitecueDesktopMcpServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly string _token;
    private readonly IReadOnlyList<ProviderToolDefinition> _tools;
    private readonly Func<string, string, CancellationToken, Task<string>> _invokeTool;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    public string EndpointUrl { get; }
    public string BearerToken => _token;

    public KitecueDesktopMcpServer(
        IReadOnlyList<ProviderToolDefinition> tools,
        Func<string, string, CancellationToken, Task<string>> invokeTool)
    {
        _tools = tools;
        _invokeTool = invokeTool;
        _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

        int port;
        using (var tcp = new TcpListener(IPAddress.Loopback, 0))
        {
            tcp.Start();
            port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        }
        EndpointUrl = $"http://127.0.0.1:{port}/mcp";
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
    }

    public void Start()
    {
        _listener.Start();
        _loop = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync().WaitAsync(_cts.Token).ConfigureAwait(false); }
            catch { break; }
            _ = Task.Run(() => HandleRequestAsync(ctx));
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx)
    {
        using var resp = ctx.Response;
        try
        {
            if (!IPAddress.IsLoopback(ctx.Request.RemoteEndPoint.Address) ||
                ctx.Request.HttpMethod != "POST" ||
                ctx.Request.Headers["Authorization"] != $"Bearer {_token}")
            {
                resp.StatusCode = 401;
                return;
            }

            using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
            string body = await reader.ReadToEndAsync(_cts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            string method = root.TryGetProperty("method", out var mEl) ? mEl.GetString() ?? "" : "";
            JsonElement? id = root.TryGetProperty("id", out var idEl) ? idEl.Clone() : null;

            object resultObj = method switch
            {
                "initialize" => new
                {
                    protocolVersion = "2024-11-05",
                    capabilities = new { tools = new { } },
                    serverInfo = new { name = "kitecue_desktop", version = "0.4.0" }
                },
                "tools/list" => new
                {
                    tools = _tools.Select(t => new
                    {
                        name = t.Name,
                        description = t.Description,
                        inputSchema = JsonSerializer.Deserialize<JsonElement>(t.ParametersJsonSchema)
                    }).ToArray()
                },
                "tools/call" => await ExecuteToolCallAsync(root, _cts.Token).ConfigureAwait(false),
                _ => new { error = new { code = -32601, message = $"Method '{method}' not supported." } }
            };

            string json = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result = resultObj });
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            resp.StatusCode = 200;
            resp.ContentType = "application/json; charset=utf-8";
            await resp.OutputStream.WriteAsync(bytes, _cts.Token).ConfigureAwait(false);
        }
        catch
        {
            resp.StatusCode = 500;
        }
    }

    private async Task<object> ExecuteToolCallAsync(JsonElement root, CancellationToken ct)
    {
        var p = root.GetProperty("params");
        string name = p.GetProperty("name").GetString() ?? "";
        string argsJson = p.TryGetProperty("arguments", out var aEl) ? aEl.GetRawText() : "{}";
        if (!_tools.Any(t => t.Name == name))
            return new { isError = true, content = new[] { new { type = "text", text = $"Tool '{name}' is not exposed." } } };

        string output = await _invokeTool(name, argsJson, ct).ConfigureAwait(false);
        return new { isError = false, content = new[] { new { type = "text", text = output } } };
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); _listener.Close(); } catch { }
        if (_loop is not null) { try { await _loop.ConfigureAwait(false); } catch { } }
        _cts.Dispose();
    }
}
