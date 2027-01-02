using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Exercita.Domain.Models;

namespace Exercita.Host.Worksheets;

public sealed record WorksheetQuestion(Guid Id, int Subject, string? Content, string? ContentFormat,
    string[]? Options, string[]? PicturePaths, Practice.Picture[]? Pictures = null, int? Grade = null);

public sealed record WorksheetPreviewRequest(Guid TeacherId, Guid StudentId, int Subject, string Title,
    List<WorksheetQuestion> Questions);

/// <summary>Too many layouts are waiting. The caller should try again shortly.</summary>
public sealed class RendererBusyException() : Exception("Too many worksheet layouts are waiting.");

public sealed class WorksheetRenderer(IConfiguration configuration)
{
    /// <summary>Seconds a single worksheet rendering may run before it is cancelled.</summary>
    private const int RenderTimeoutSeconds = 60;

    /// <summary>Seconds a layout may wait for a slot before the caller is told to try again.</summary>
    private const int LayoutWaitSeconds = 30;

    /// <summary>Smallest accepted renderer output; a shorter output means the renderer failed.</summary>
    private const int MinRenderedBytes = 5;

    /// <summary>Largest accepted renderer output (32 MiB).</summary>
    private const int MaxRenderedBytes = 32 * 1024 * 1024;

    // A layout starts Chromium. Page images, QR stamps and scans only need Node and a canvas, so they have
    // their own slots and a queue of layouts never holds up a page that is already laid out.
    private readonly SemaphoreSlim layouts = new(Limit(configuration, "Worksheets:LayoutConcurrency", 2));
    private readonly SemaphoreSlim quickJobs = new(Limit(configuration, "Worksheets:PageConcurrency", 2));
    private readonly int maxWaitingLayouts = Limit(configuration, "Worksheets:LayoutQueue", 24);
    private int waitingLayouts;

    private readonly Lazy<string> revision = new(() => ReadRevision(RendererDirectory(configuration)));

    /// <summary>Identifies the installed layout code, so a stored preview is not reused after it changes.</summary>
    public string Revision => revision.Value;

    public Task<byte[]> RenderAsync(WorksheetPreviewRequest request, CancellationToken ct) => RunAsync(request, ct);

    /// <summary>Runs one renderer job. Set <paramref name="quick"/> for jobs that do not start Chromium.</summary>
    public async Task<byte[]> RunAsync(object request, CancellationToken ct, bool quick = false)
    {
        var slots = quick ? quickJobs : layouts;
        if (quick) await WaitForQuickSlotAsync(ct);
        else await WaitForLayoutSlotAsync(ct);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(RenderTimeoutSeconds));
            return await ExecuteAsync(request, timeout.Token);
        }
        finally { slots.Release(); }
    }

    private async Task WaitForQuickSlotAsync(CancellationToken ct)
    {
        if (!await quickJobs.WaitAsync(TimeSpan.FromSeconds(RenderTimeoutSeconds), ct))
            throw new TimeoutException("No renderer slot became available.");
    }

    private async Task WaitForLayoutSlotAsync(CancellationToken ct)
    {
        if (layouts.Wait(0, CancellationToken.None)) return;
        try
        {
            if (Interlocked.Increment(ref waitingLayouts) > maxWaitingLayouts ||
                !await layouts.WaitAsync(TimeSpan.FromSeconds(LayoutWaitSeconds), ct))
                throw new RendererBusyException();
        }
        finally { Interlocked.Decrement(ref waitingLayouts); }
    }

    private async Task<byte[]> ExecuteAsync(object request, CancellationToken token)
    {
        var start = new ProcessStartInfo("node") { WorkingDirectory = RendererDirectory(configuration), RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("render.cjs");
        start.Environment["WORKSHEET_IMAGE_ORIGINS"] = configuration["Worksheets:ImageOrigins"] ?? "";
        start.Environment["WORKSHEET_CHROMIUM"] = configuration["Worksheets:Chromium"] ?? "";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start worksheet renderer.");
        using var registration = token.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { } });
        using var output = new MemoryStream();
        var error = process.StandardError.ReadToEndAsync(token);
        var read = process.StandardOutput.BaseStream.CopyToAsync(output, token);
        await JsonSerializer.SerializeAsync(process.StandardInput.BaseStream, request, JsonSerializerOptions.Web, token);
        process.StandardInput.Close();
        await Task.WhenAll(process.WaitForExitAsync(token), read, error);
        if (process.ExitCode != 0 || output.Length < MinRenderedBytes || output.Length > MaxRenderedBytes)
            throw new InvalidDataException("Worksheet rendering failed.");
        return output.ToArray();
    }

    private static int Limit(IConfiguration configuration, string key, int standard) =>
        Math.Max(1, configuration.GetValue<int?>(key) ?? standard);

    private static string RendererDirectory(IConfiguration configuration) =>
        configuration["Worksheets:RendererPath"] ?? Path.Combine(AppContext.BaseDirectory, "renderer");

    private static string ReadRevision(string directory)
    {
        if (!Directory.Exists(directory)) return "";
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in Directory.EnumerateFiles(directory)
            .Where(f => f.EndsWith("package-lock.json", StringComparison.Ordinal) ||
                f.EndsWith(".cjs", StringComparison.Ordinal) && !f.EndsWith(".test.cjs", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal))
            hash.AppendData(File.ReadAllBytes(file));
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
