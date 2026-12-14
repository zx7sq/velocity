using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Velocity;

// One request at a time. Never put device codes or session data on the command line.
internal sealed class CloudSession : IAsyncDisposable
{
    internal const string Fortnite = "100013311";
    internal sealed class CloudError(string code, string message) : IOException(message)
    {
        public string Code { get; } = code;
    }
    readonly Process service;
    readonly string cloudDirectory;
    int serial;
    readonly DirectoryInfo? qosDirectory;
    string? qosStatus;
    public string PriorityStatus
    {
        get
        {
            if (qosDirectory == null) return "Network priority off";
            if (qosStatus != null) return qosStatus;
            try
            {
                var input = File.ReadAllText(Path.Combine(qosDirectory.FullName,"input"));
                var video = File.ReadAllText(Path.Combine(qosDirectory.FullName,"video"));
                if (input.Length > 0 && video.Length > 0)
                    return qosStatus = $"Windows priority    â€¢    Input {input}    â€¢    Video feedback {video}";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return "Windows priority requested â€¢ waiting for flow status";
        }
    }

    public CloudSession(string? directory = null, bool priority = false, bool frameGeneration = false, bool sharpen = false)
    {
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Velocity.Session.exe"))
        {
            WorkingDirectory = AppContext.BaseDirectory, CreateNoWindow = true,
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true
        };
        info.ArgumentList.Add("--data-dir");
        cloudDirectory = directory ?? Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData), "Velocity", "Cloud");
        info.ArgumentList.Add(cloudDirectory);
        info.Environment.Remove("VELOCITY_QOS_DIR");
        info.Environment["VELOCITY_FRAME_GEN"] = frameGeneration ? "1" : "0";
        info.Environment["VELOCITY_SHARPEN"] = sharpen ? "1" : "0";
        if (priority)
        {
            try
            {
                qosDirectory = Directory.CreateTempSubdirectory("VelocityQoS-");
                info.Environment["VELOCITY_QOS_DIR"] = qosDirectory.FullName;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        service = Process.Start(info) ?? throw new IOException("Session service could not start.");
    }

    public async Task<JsonNode> Call(string method, object? args, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var id = (++serial).ToString();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(100));
        var input = service.StandardInput;
        await input.WriteLineAsync(JsonSerializer.Serialize(new { type="request", method, id, @params=args ?? new {} }));
        try
        {
            JsonNode? response = null;
            // Once a seat is acknowledged, receive the handoff even on cancellation
            // so the caller can release that exact seat in its finally block.
            using var handoff = new CancellationTokenSource();
            while (await service.StandardOutput.ReadLineAsync(response == null ? timeout.Token : handoff.Token) is string line)
            {
                var msg = JsonNode.Parse(line)!;
                if (msg["type"]?.ToString() == "event" && response != null &&
                    msg["name"]?.ToString() == "session.allocation.settled" &&
                    msg["payload"]?["requestId"]?.ToString() == id)
                {
                    if (msg["payload"]?["outcome"]?.ToString() != "handed-off")
                        throw new IOException("GeForce NOW could not confirm the allocation.");
                    return response;
                }
                if (msg["id"]?.ToString() != id || msg["type"]?.ToString() != "response") continue;
                if (msg["ok"]?.GetValue<bool>() != true)
                    throw new CloudError(msg["error"]?["code"]?.ToString() ?? "",
                        msg["error"]?["message"]?.ToString() ?? $"Failed to complete {method}.");
                response = msg["result"] ?? new JsonObject();
                if (method != "session.create" || response["session"]?["sessionId"] == null) return response;
                // CloudMatch releases unacknowledged seats. Wait until ownership is confirmed.
                handoff.CancelAfter(TimeSpan.FromSeconds(20));
                await input.WriteLineAsync(JsonSerializer.Serialize(new {type="ack", id}));
            }
            throw new IOException("Velocity Session closed unexpectedly.");
        }
        catch (OperationCanceledException)
        {
            if (!service.HasExited) await input.WriteLineAsync(JsonSerializer.Serialize(new {type="cancel", id}));
            if (!cancellation.IsCancellationRequested) throw new TimeoutException($"Timed out during {method}.");
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            service.StandardInput.Close();
            using var deadline = new CancellationTokenSource(6000);
            await service.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException) { if (!service.HasExited) service.Kill(true); }
        finally
        {
            service.Dispose();
            if (qosDirectory != null)
            {
                try
                {
                    File.Delete(Path.Combine(qosDirectory.FullName,"video"));
                    File.Delete(Path.Combine(qosDirectory.FullName,"input"));
                    qosDirectory.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    public async Task Initialize(CancellationToken ct)
    {
        await Call("core.hello", new { protocolVersion=6 }, ct);
        await Call("settings.set", new {key="automaticBugReports", value="disabled"}, ct);
    }

    public async Task SignIn(Action<string,Uri?> display, bool remember, CancellationToken ct)
    {
        if ((await Call("auth.session.get", null, ct))["session"] != null) return;
        var login = await Call("auth.device.start", null, ct);
        var attemptId = login["attemptId"]!.ToString();
        try
        {
            var url = new Uri(login["verificationUriComplete"]!.ToString());
            if (url.Scheme != "https" || !(url.Host == "nvidia.com" || url.Host.EndsWith(".nvidia.com")
                || url.Host == "geforcenow.com" || url.Host.EndsWith(".geforcenow.com")))
                throw new IOException("Unexpected device login site. Sign-in cancelled.");
            display($"Approve OpenNOW on NVIDIAâ€™s site. Device code  {login["userCode"]}", url);
            int wait = (login["intervalSeconds"]?.GetValue<int>() ?? 5) * 1000;
            while (true)
            {
                await Task.Delay(Math.Clamp(wait,1000,60000), ct);
                var poll = await Call("auth.device.poll", new {attemptId}, ct);
                var state = poll["status"]?.ToString();
                if (state == "authorized") break;
                if (state is not ("pending" or "slow_down"))
                    throw new IOException(poll["error"]?.ToString() ?? "Sign-in ended.");
                wait = poll["retryAfterMs"]?.GetValue<int>() ?? wait;
            }
            await Call("auth.device.complete", new {attemptId, staySignedIn=remember}, ct);
        }
        catch
        {
            await Call("auth.device.cancel", new {attemptId}, CancellationToken.None);
            throw;
        }
    }

    public async Task Configure(int profile, CancellationToken ct)
    {
        await Call("settings.set", new {key="resolution",value=profile==2 ? "1280x720" : "1920x1080"},ct);
        await Call("settings.set", new {key="fps",value=60},ct);
        await Call("settings.set", new {key="maxBitrateMbps",value=profile switch {1=>40,2=>15,_=>25}},ct);
        await Call("settings.set", new {key="codec",value="h264"},ct);
        // session.create already validates the codec with a fresh capability probe.
    }

    public Task<JsonNode> Allocate(CancellationToken ct, Action<string> status)
    {
        // A local interruption should resume before attempting a fresh launch.
        // On a clean start the service also checks admission and NVIDIA reports
        // conflicts (including sessions started on another device).
        bool interrupted = File.Exists(Path.Combine(cloudDirectory, "unresolved-allocation.json"))
            || File.Exists(Path.Combine(cloudDirectory, "pending-session-cleanup.json"));
        return RecoverOnce(() => RequestSeat(ct), async () =>
        {
            var response = await Call("session.remote.list", null, ct);
            return response["sessions"] as JsonArray;
        }, status, interrupted, async sessionId =>
        {
            var claimed = await Call("session.claim", new { sessionId }, ct);
            return claimed["session"] ?? throw new IOException("NVIDIA did not return the existing session.");
        });
    }

    internal static async Task<JsonNode> RecoverOnce(Func<Task<JsonNode>> request,
        Func<Task<JsonArray?>> discover, Action<string> status, bool interrupted,
        Func<string, Task<JsonNode>> claim)
    {
        async Task<JsonNode?> Resume()
        {
            status("Checking NVIDIA for a previous game session…");
            var sessions = await discover();
            if (sessions == null)
                throw new IOException("Couldn’t verify the previous session. Try Connect and play again.");
            if (sessions.Count == 0) return null;
            var existing = sessions.OfType<JsonObject>().FirstOrDefault(s => s["appId"]?.ToString() == Fortnite);
            if (existing == null)
                throw new IOException("Finish the other game in GeForce NOW before starting Fortnite.");
            var id = existing["sessionId"]?.ToString();
            if (string.IsNullOrWhiteSpace(id))
                throw new IOException("NVIDIA could not identify the previous session.");
            status("Reconnecting to your Fortnite session…");
            return await claim(id);
        }

        if (interrupted && await Resume() is { } resumed) return resumed;
        status("Checking the Fortnite library entry and requesting a seat…");
        try { return await request(); }
        catch (CloudError ex) when (ex.Code == "session_conflict")
        {
            // Never repeat a create after a server conflict or ambiguous result.
            var existing = await Resume();
            if (existing != null) return existing;
            throw;
        }
        catch (CloudError ex) when (ex.Code is "session_allocation_recovery_required" or "session_cleanup_pending")
        {
            if (!interrupted)
            {
                if (await Resume() is { } session) return session;
                status("No active session found. Requesting a Fortnite seat…");
                try { return await request(); }
                catch (CloudError retry) when (retry.Code is "session_allocation_recovery_required" or "session_cleanup_pending")
                {
                    throw Unconfirmed(retry);
                }
            }
            throw Unconfirmed(ex);
        }

        static IOException Unconfirmed(Exception cause) => new(
            "The previous session is still unconfirmed. Check the original NVIDIA account and try again later.", cause);
    }

    async Task<JsonNode> RequestSeat(CancellationToken ct)
    {
        var catalog = await Call("catalog.game.get", new {variantId=Fortnite},ct);
        var game = catalog["game"] ?? throw new IOException("NVIDIA did not return the Fortnite library entry.");
        var appId = game["id"]!.ToString();
        if (!game["title"]!.ToString().StartsWith("Fortnite", StringComparison.OrdinalIgnoreCase))
            throw new IOException("NVIDIA returned a different title. No session started.");
        // The native create path repeats launch inspection for this exact
        // account and variant, checks the library revision and validates H.264.
        var scope = catalog["scope"] ?? throw new IOException("NVIDIA did not confirm the signed-in account.");
        var result = await Call("session.create",new {appId=Fortnite, catalogAppId=appId, variantId=Fortnite,
            scope, title="Fortnite", store="EPIC", appLaunchMode="default", maxEntitledFps=60},ct);
        return result["session"] ?? throw new IOException("NVIDIA did not assign a seat.");
    }
}
