using System.Text.Json;
using Exercita.Host.Worksheets;
using Microsoft.Extensions.Configuration;

namespace Exercita.Service.Tests;

/// <summary>A renderer directory whose script records each run and can be held, so a test decides when a job ends.</summary>
internal sealed class StubRenderer : IDisposable
{
    private const string Script = """
        const fs = require('node:fs')
        const chunks = []
        process.stdin.on('data', c => chunks.push(c)).on('end', async () => {
          const input = JSON.parse(Buffer.concat(chunks))
          fs.appendFileSync('runs.log', (input.action ?? input.title) + '\n')
          while (!input.action && fs.existsSync('hold')) await new Promise(r => setTimeout(r, 20))
          process.stdout.write(JSON.stringify(input.action
            ? input.pages.map(p => 'image-' + p)
            : { pdf: Buffer.from('pdf of ' + input.title).toString('base64'), count: input.questions.length,
                ranges: input.questions.map((_, i) => ({ start: i + 1, end: i + 1 })) }))
        })
        """;

    private readonly string directory = Directory.CreateTempSubdirectory("exercita-renderer-").FullName;
    private string HoldFile => Path.Combine(directory, "hold");

    public StubRenderer() => File.WriteAllText(Path.Combine(directory, "render.cjs"), Script);

    public KeyValuePair<string, string?> Setting => new("Worksheets:RendererPath", directory);

    public IConfiguration Configuration(params (string Key, string Value)[] more) => new ConfigurationBuilder()
        .AddInMemoryCollection(more.Select(x => new KeyValuePair<string, string?>(x.Key, x.Value)).Append(Setting)).Build();

    public static object Paper(string title, int questions = 1) =>
        new { title, questions = Enumerable.Range(1, questions) };

    public void Hold() => File.WriteAllText(HoldFile, "");
    public void Release() => File.Delete(HoldFile);

    public string[] Runs => File.Exists(Path.Combine(directory, "runs.log"))
        ? File.ReadAllLines(Path.Combine(directory, "runs.log")) : [];

    public async Task StartedAsync(int count)
    {
        for (var i = 0; i < 400 && Runs.Length < count; i++) await Task.Delay(25);
        Assert.Equal(count, Runs.Length);
    }

    public void Dispose()
    {
        Release();
        try { Directory.Delete(directory, true); }
        catch (IOException) { } // A stopped process may still be letting go of its working directory.
        catch (UnauthorizedAccessException) { }
    }
}
