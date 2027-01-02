using System.Diagnostics;
using System.Text.Json;
using Exercita.Domain.Models;

namespace Exercita.Host.Worksheets;

public sealed record WorksheetQuestion(Guid Id, int Subject, string? Content, string? ContentFormat,
    string[]? Options, string[]? PicturePaths, Practice.Picture[]? Pictures = null, int? Grade = null);

public sealed record WorksheetPreviewRequest(Guid TeacherId, Guid StudentId, int Subject, string Title,
    List<WorksheetQuestion> Questions);

public sealed class WorksheetRenderer(IConfiguration configuration)
{
    /// <summary>Number of worksheet renderings allowed to run at the same time.</summary>
    private const int MaxConcurrentRenders = 2;

    /// <summary>Seconds a single worksheet rendering may run before it is cancelled.</summary>
    private const int RenderTimeoutSeconds = 60;

    /// <summary>Smallest accepted renderer output; a shorter output means the renderer failed.</summary>
    private const int MinRenderedBytes = 5;

    /// <summary>Largest accepted renderer output (32 MiB).</summary>
    private const int MaxRenderedBytes = 32 * 1024 * 1024;

    private readonly SemaphoreSlim slots = new(MaxConcurrentRenders);

    public Task<byte[]> RenderAsync(WorksheetPreviewRequest request, CancellationToken ct) => RunAsync(request, ct);

    public async Task<byte[]> RunAsync(object request, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(RenderTimeoutSeconds));
        var token = timeout.Token;
        await slots.WaitAsync(token);
        try
        {
            var directory = configuration["Worksheets:RendererPath"] ?? Path.Combine(AppContext.BaseDirectory, "renderer");
            var start = new ProcessStartInfo("node") { WorkingDirectory = directory, RedirectStandardInput = true,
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
        finally { slots.Release(); }
    }
}
