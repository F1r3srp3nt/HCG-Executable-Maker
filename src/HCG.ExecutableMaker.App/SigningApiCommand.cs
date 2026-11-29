using System.Text.Json;
using HCG.ExecutableMaker.Account;
using HCG.ExecutableMaker.Account.Store;
using HCG.ExecutableMaker.App.Services;
using HCG.ExecutableMaker.BuildEngine.SigningApi;
using HCG.ExecutableMaker.Core;
using HCG.Signing.Contract;
using Microsoft.Extensions.DependencyInjection;

namespace HCG.ExecutableMaker.App;

/// <summary>
/// <c>HCGExecutableMaker --signing-api capabilities</c> and
/// <c>HCGExecutableMaker --signing-api run --request &lt;request.json&gt; [--stdin-control]</c>: the local signing
/// interface (hcg-signing/1) other HCG apps call, HCG Signing Studio first. Standard output carries only the protocol
/// (one JSON object for capabilities; JSON Lines events for run); anything else the engine prints goes to standard error.
/// Exit codes: 0 done, 1 the operation failed (a result or error event says why), 2 invalid request, 130 cancelled.
/// </summary>
internal static class SigningApiCommand
{
    public static int Run(string[] args)
    {
        var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
        Console.SetOut(Console.Error); // nothing but the protocol on standard output
        string? Arg(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();
        var verb = args.SkipWhile(a => a != SigningProtocol.CommandFlag).Skip(1).FirstOrDefault();
        if (verb == "capabilities")
        {
            stdout.WriteLine(JsonSerializer.Serialize(SigningApiService.Capabilities(HostInfo.ExecutablePath, OperatingSystem.IsMacOS()), SigningProtocol.Lenient));
            return 0;
        }
        var gate = new object();
        void Emit(SigningEvent e) { lock (gate) stdout.WriteLine(JsonSerializer.Serialize(e, SigningProtocol.Lenient)); }
        int Error(string code, string text, int exit) { Emit(new SigningEvent { Type = EventType.Error, Code = code, Text = text }); return exit; }
        if (verb != "run" || Arg("--request") is not { } requestPath)
            return Error("usage", $"Usage: {SigningProtocol.CommandFlag} capabilities | {SigningProtocol.CommandFlag} run --request <request.json> [--stdin-control]", 2);

        SigningRequest request;
        try
        {
            var bytes = File.ReadAllBytes(Path.GetFullPath(requestPath));
            if (bytes.Length > 1024 * 1024) return Error("bad-request", "The request is larger than 1 MB.", 2);
            request = JsonSerializer.Deserialize<SigningRequest>(bytes, SigningProtocol.Json) ?? throw new JsonException("empty");
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Error("bad-request", "The request could not be read: " + ex.Message, 2);
        }
        if (SigningApiService.Validate(request) is { Count: > 0 } problems) return Error("bad-request", string.Join(" ", problems), 2);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        if (args.Contains("--stdin-control"))
            _ = Task.Run(() =>
            {
                // "cancel" on standard input, or standard input closing (the client went away), cancels the run.
                try { while (Console.In.ReadLine() is { } line) if (line.Trim() == "cancel") break; } catch (IOException) { }
                cts.Cancel();
            });

        var paths = AppPaths.CreateDefault();
        paths.EnsureCreated();
        var runner = new HCG.ExecutableMaker.Infrastructure.Processes.ProcessRunner();
        var api = new SigningApiService(runner, paths.LogsDirectory);
        Emit(new SigningEvent { Type = EventType.Log, Text = $"{HostInfo.BuildIdentity} · {SigningProtocol.Id} · {request.Operation}" });
        try
        {
            object result;
            var exit = 0;
            switch (request.Operation)
            {
                case SigningOperation.Inspect: result = api.InspectAsync(request.Inspect!, cts.Token).GetAwaiter().GetResult(); break;
                case SigningOperation.Diagnose: result = api.DiagnoseAsync(request.Diagnose ?? new DiagnoseRequest(false, null), cts.Token).GetAwaiter().GetResult(); break;
                case SigningOperation.Products: result = Products(paths, request.Products?.Store, cts.Token); break;
                case SigningOperation.Preview: result = api.PreviewAsync(request.Sign!, cts.Token).GetAwaiter().GetResult(); break;
                case SigningOperation.Sign:
                    var signed = api.SignAsync(request.Sign!, Emit, cts.Token).GetAwaiter().GetResult();
                    exit = signed.Succeeded ? 0 : 1;
                    result = signed;
                    break;
                default: result = api.StoreHandoffAsync(request.StoreHandoff!, cts.Token).GetAwaiter().GetResult(); break;
            }
            Emit(new SigningEvent { Type = EventType.Result, Result = JsonSerializer.SerializeToElement(result, SigningProtocol.Lenient) });
            return exit;
        }
        catch (OperationCanceledException) { return Error("cancelled", "Cancelled. Files made before the cancellation stay in the output folder; the input was not changed.", 130); }
        catch (SigningApiException ex) { return Error(ex.Code, ex.Message, 1); }
        catch (Exception ex) { return Error("failed", $"{ex.GetType().Name}: {HCG.ExecutableMaker.Security.SecretRedactor.Redact(ex.Message)}", 1); }
    }

    /// <summary>Products this Maker's HCG session may publish, from HCG Store (the same session and client as Ship to Store).</summary>
    private static object Products(AppPaths paths, string? store, CancellationToken ct)
    {
        using var services = Composition.Build(paths);
        var account = services.GetRequiredService<HcgAccountService>();
        account.InitializeAsync(ct).GetAwaiter().GetResult();
        if (!account.IsSignedIn)
            return new { available = false, reason = $"Executable Maker is not signed in with HCG ({account.Status}: {account.Message}). Sign in in Executable Maker (Account) to read the products you may publish.", products = Array.Empty<object>() };
        var factory = services.GetRequiredService<StoreClientFactory>();
        var origin = StoreOrigin.Parse(store) ?? factory.OriginAsync().GetAwaiter().GetResult();
        if (StoreSessionPolicy.Refusal(account.Configuration, origin) is { } refusal) return new { available = false, reason = refusal, products = Array.Empty<object>() };
        try
        {
            var client = factory.Create(origin);
            var who = client.WhoAmIAsync(ct).GetAwaiter().GetResult();
            var o = SigningApiService.Products(client.ProductsAsync(ct).GetAwaiter().GetResult(), origin.ToString(), who.Email ?? who.Sub);
            o["available"] = true;
            return o;
        }
        catch (HcgStoreException ex) { return new { available = false, reason = $"HCG Store answered {ex.Code} (HTTP {ex.Status}): {ex.Message}", products = Array.Empty<object>() }; }
        catch (HttpRequestException ex) { return new { available = false, reason = "HCG Store could not be reached: " + ex.Message, products = Array.Empty<object>() }; }
    }
}
