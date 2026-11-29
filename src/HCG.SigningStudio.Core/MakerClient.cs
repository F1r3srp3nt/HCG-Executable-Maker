using System.Diagnostics;
using System.Text.Json;
using HCG.Signing.Contract;

namespace HCG.SigningStudio.Core;

public sealed class MakerOperationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Runs operations in a compatible Executable Maker. Maker is started directly (never through a shell) with a fixed
/// argument list; the request goes in a JSON file Studio writes in its own temporary folder (readable by this user only),
/// so nothing from an imported request ever becomes part of a command line. Events stream back as JSON Lines;
/// cancellation writes "cancel" to Maker's standard input, then stops it if it does not end.
/// </summary>
public sealed class MakerClient(MakerInstallation maker, string workDirectory)
{
    public MakerInstallation Maker { get; } = maker.IsCompatible || maker.Capabilities is not null ? maker
        : throw new ArgumentException("Signing Studio uses only an Executable Maker that answered with its capabilities.", nameof(maker));

    public static readonly TimeSpan CancelGrace = TimeSpan.FromSeconds(15);

    /// <summary>The exact arguments Maker is started with for a request file (no request data in them).</summary>
    public static IReadOnlyList<string> RunArguments(string requestFile) => [SigningProtocol.CommandFlag, "run", "--request", requestFile, "--stdin-control"];

    public async Task<JsonElement> RunAsync(SigningRequest request, Action<SigningEvent> onEvent, CancellationToken ct)
    {
        Directory.CreateDirectory(workDirectory);
        var file = Path.Combine(workDirectory, $"request-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(request with { Protocol = SigningProtocol.Id }, SigningProtocol.Json), ct).ConfigureAwait(false);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        try
        {
            JsonElement? result = null;
            SigningEvent? error = null;
            await RunProcessAsync(RunArguments(file), stdinControl: true, line =>
            {
                SigningEvent? e;
                try { e = JsonSerializer.Deserialize<SigningEvent>(line, SigningProtocol.Lenient); }
                catch (JsonException) { e = new SigningEvent { Type = EventType.Log, Text = line }; }
                if (e is null) return;
                if (e.Type == EventType.Result) result = e.Result;
                else if (e.Type == EventType.Error) error = e;
                onEvent(e);
            }, err => onEvent(new SigningEvent { Type = EventType.Log, Text = err }), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (result is { } r) return r;
            if (error is { } x) throw new MakerOperationException(x.Code ?? "failed", x.Text ?? "Executable Maker reported an error.");
            throw new MakerOperationException("no-result", "Executable Maker ended without a result.");
        }
        finally { try { File.Delete(file); } catch (IOException) { } }
    }

    /// <summary>
    /// Ship to Store with the handoff's manifest — Maker's own --ship-to-store, the same integration Maker's page uses. It
    /// creates a PRIVATE draft (a TEST-signed manifest only on a TEST Store on this computer) and writes a receipt.
    /// </summary>
    public async Task<JsonElement> ShipToStoreAsync(string manifest, string? store, Action<string> onLine, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(manifest) || !File.Exists(manifest)) throw new MakerOperationException("bad-request", "The handoff manifest is missing.");
        var receipt = Path.Combine(workDirectory, $"store-receipt-{Guid.NewGuid():N}.json");
        var args = new List<string> { "--ship-to-store", "--manifest", manifest, "--json-receipt", receipt };
        if (store is not null)
        {
            if (!Uri.TryCreate(store, UriKind.Absolute, out var u) || !(u.Scheme == Uri.UriSchemeHttps || (u.Scheme == Uri.UriSchemeHttp && u.IsLoopback)))
                throw new MakerOperationException("bad-request", "The Store address must be https (or http on this computer).");
            args.AddRange(["--store", u.GetLeftPart(UriPartial.Authority) + "/"]);
        }
        var exit = await RunProcessAsync(args, stdinControl: false, onLine, onLine, ct).ConfigureAwait(false);
        if (exit == 0 && File.Exists(receipt))
        {
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(receipt, ct).ConfigureAwait(false));
            return doc.RootElement.Clone();
        }
        throw new MakerOperationException(exit switch { 3 => "not-signed-in", 8 => "test-signature-refused", 5 or 4 => "store-unavailable", _ => "ship-failed" },
            exit switch
            {
                3 => "Executable Maker is not signed in with HCG (or the session may not go to this Store). Sign in in Executable Maker, then try again.",
                8 => "These files carry a TEST signature: Maker sends them only to a TEST Store on this computer, never to a real HCG Store.",
                _ => $"Ship to Store did not complete (exit {exit}); the log above says why. Nothing was published.",
            });
    }

    private async Task<int> RunProcessAsync(IReadOnlyList<string> args, bool stdinControl, Action<string> onStdout, Action<string> onStderr, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(Maker.Path)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false,
            WorkingDirectory = workDirectory,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new MakerOperationException("not-started", "Executable Maker could not be started.");
        if (!stdinControl) p.StandardInput.Close();
        var outTask = Pump(p.StandardOutput, onStdout);
        var errTask = Pump(p.StandardError, onStderr);
        using (ct.Register(() =>
        {
            try
            {
                if (stdinControl && !p.HasExited) { p.StandardInput.WriteLine("cancel"); p.StandardInput.Close(); }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { }
            _ = Task.Delay(CancelGrace).ContinueWith(_ => { try { if (!p.HasExited) p.Kill(true); } catch (InvalidOperationException) { } }, TaskScheduler.Default);
        }))
        {
            await p.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await Task.WhenAll(outTask, errTask).ConfigureAwait(false);
        }
        return p.ExitCode;
    }

    private static async Task Pump(StreamReader reader, Action<string> onLine)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line) if (line.Length > 0) onLine(line);
    }
}
