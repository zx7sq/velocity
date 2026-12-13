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
                    return qosStatus = $"Windows priority    •    Input {input}    •    Video feedback {video}";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return "Windows priority requested • waiting for flow status";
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
        info.ArgumentList.Add(directory ?? Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData), "Velocity", "Cloud"));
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
            display($"Approve OpenNOW on NVIDIA’s site. Device code  {login["userCode"]}", url);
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
        await Call("streamer.detect", null, ct);
    }

    public async Task<JsonNode> Allocate(CancellationToken ct, Action<string> status)
    {
        var existing = await FindFortniteSession(ct, status);
        if (existing != null)
        {
            status("Reconnecting to your Fortnite session…");
            var claimed = await Call("session.claim", new { sessionId = existing["sessionId"]!.ToString() }, ct);
            return claimed["session"] ?? throw new IOException("NVIDIA did not return the existing session.");
        }
        return await RecoverOnce(() => RequestSeat(ct), async () =>
        {
            status("Checking NVIDIA for a previous game session…");
            var response = await Call("session.remote.list", null, ct);
            return response["sessions"] as JsonArray;
        }, status);
    }

    async Task<JsonNode?> FindFortniteSession(CancellationToken ct, Action<string> status)
    {
        status("Checking NVIDIA for an active session…");
        JsonArray? sessions;
        try { sessions = (await Call("session.remote.list", null, ct))["sessions"] as JsonArray; }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            status("Could not check for an active session. Requesting a new seat…");
            return null;
        }
        if (sessions == null || sessions.Count == 0) return null;
        // The core stores the appId sent to session.create (Fortnite), not the catalog game ID.
        return sessions.OfType<JsonObject>().FirstOrDefault(session => session["appId"]?.ToString() == Fortnite)
            ?? throw new IOException("An active session for another game is running. Finish it in GeForce NOW, then select Connect and play.");
    }

    internal static async Task<JsonNode> RecoverOnce(Func<Task<JsonNode>> request,
        Func<Task<JsonArray?>> discover, Action<string> status)
    {
        // Only retry a local refusal before allocation. A timed-out create may already own a seat.
        try { return await request(); }
        catch (CloudError ex) when (ex.Code is "session_allocation_recovery_required" or "session_cleanup_pending")
        {
            var sessions = await discover();
            if (sessions == null)
                throw new IOException("Couldn’t verify the previous session. Try Connect and play again.");
            if (sessions.Count > 0)
                throw new IOException("NVIDIA still lists a previous session. Finish it in GeForce NOW or wait for it to expire, then select Connect and play.");

            // The service alone verifies ownership and clears records after complete discovery.
            status("No active session found. Requesting a Fortnite seat…");
            try { return await request(); }
            catch (CloudError retry) when (retry.Code is "session_allocation_recovery_required" or "session_cleanup_pending")
            {
                throw new IOException("The previous session is still unconfirmed. Check that you’re signed in with the original NVIDIA account and try again later.", retry);
            }
        }
    }

    async Task<JsonNode> RequestSeat(CancellationToken ct)
    {
        var game = (await Call("catalog.game.get", new {variantId=Fortnite},ct))["game"]!;
        var appId = game["id"]!.ToString();
        if (!game["title"]!.ToString().StartsWith("Fortnite", StringComparison.OrdinalIgnoreCase))
            throw new IOException("NVIDIA returned a different title. No session started.");
        var check = await Call("catalog.launch.inspect",new {appId,variantId=Fortnite},ct);
        if (check["decision"]?["status"]?.ToString() != "ready")
            throw new IOException(check["decision"]?["message"]?.ToString() ?? "Check your Epic Games link and Fortnite library entry in GeForce NOW.");
        var result = await Call("session.create",new {appId=Fortnite, catalogAppId=appId, variantId=Fortnite,
            scope=check["scope"], title="Fortnite", store="EPIC", appLaunchMode="default", maxEntitledFps=60},ct);
        return result["session"] ?? throw new IOException("NVIDIA did not assign a seat.");
    }
}
