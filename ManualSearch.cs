using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

// One small piece of a manual, with the place it came from.
record ManualChunk(string File, int Page, string Text, float[] Vector);

// Day 8: reads PDF files from the "manuals" folder and searches them by meaning.
// Day 9: saves the embeddings, so a restart does not pay for them again.
class ManualSearch(IHttpClientFactory factory, IWebHostEnvironment env, ILogger<ManualSearch> logger)
{
    const int ChunkSize = 700; // characters
    const int Overlap = 120;   // repeated text, so a sentence cut at the edge is not lost
    const int BatchSize = 32;  // chunks sent to the embedding model in one call
    const double MinScore = 0.25; // tune this by looking at the scores in the log

    readonly SemaphoreSlim gate = new(1, 1);
    List<ManualChunk>? chunks; // filled once, on the first question

    public async Task<List<ManualChunk>> SearchAsync(string question, CancellationToken ct)
    {
        try
        {
            var all = await GetChunksAsync(ct);
            if (all.Count == 0) return [];

            var vector = (await Embeddings.CreateAsync([question], factory, ct))[0];
            var top = all
                .Select(c => (Chunk: c, Score: Embeddings.Similarity(vector, c.Vector)))
                .OrderByDescending(x => x.Score)
                .Take(3)
                .ToList();

            foreach (var x in top)
                logger.LogInformation("Manual score {Score:F2} {File} page {Page}", x.Score, x.Chunk.File, x.Chunk.Page);

            return top.Where(x => x.Score >= MinScore).Select(x => x.Chunk).ToList();
        }
        catch (Exception ex) when (
            ex is HttpRequestException or JsonException or InvalidOperationException
            || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogError(ex, "Manual search failed"); // chat still works without it
            return [];
        }
    }

    async Task<List<ManualChunk>> GetChunksAsync(CancellationToken ct)
    {
        if (chunks is not null) return chunks;

        await gate.WaitAsync(ct); // two users at once must not read the PDFs twice
        try
        {
            if (chunks is not null) return chunks;

            var saved = LoadCache();
            var current = new Dictionary<string, List<ManualChunk>>(); // key = fingerprint of one PDF

            foreach (var path in FindPdfs())
            {
                var key = Fingerprint(path);
                if (saved.TryGetValue(key, out var old))
                {
                    current[key] = old;
                    logger.LogInformation("{File}: {Count} chunks from cache", Path.GetFileName(path), old.Count);
                    continue;
                }

                var fresh = await EmbedPdfAsync(path, ct);
                if (fresh.Count == 0) continue; // unreadable or scanned, try again next time
                current[key] = fresh;
                SaveCache(current); // save after each PDF, so a later failure loses nothing
                logger.LogInformation("{File}: {Count} new chunks", Path.GetFileName(path), fresh.Count);
            }

            chunks = current.Values.SelectMany(c => c).ToList();
            logger.LogInformation("Manuals ready: {Count} chunks", chunks.Count);
            return chunks;
        }
        finally
        {
            gate.Release();
        }
    }

    string[] FindPdfs()
    {
        var folder = Path.Combine(env.ContentRootPath, "manuals");
        return Directory.Exists(folder) ? Directory.GetFiles(folder, "*.pdf") : [];
    }

    async Task<List<ManualChunk>> EmbedPdfAsync(string path, CancellationToken ct)
    {
        var file = Path.GetFileName(path);
        var pieces = new List<(int Page, string Text)>();
        try
        {
            using var pdf = PdfDocument.Open(path);
            foreach (var page in pdf.GetPages())
                foreach (var text in Split(ContentOrderTextExtractor.GetText(page)))
                    pieces.Add((page.Number, text));
        }
        catch (Exception ex) // one broken PDF must not stop the others
        {
            logger.LogError(ex, "Could not read {File}", file);
            return [];
        }

        if (pieces.Count == 0)
            logger.LogWarning("{File} has no text. It may be a scanned PDF.", file);

        var ready = new List<ManualChunk>();
        foreach (var batch in pieces.Chunk(BatchSize))
        {
            var vectors = await Embeddings.CreateAsync(batch.Select(p => p.Text), factory, ct);
            ready.AddRange(batch.Select((p, i) => new ManualChunk(file, p.Page, p.Text, vectors[i])));
        }
        return ready;
    }

    // Changes when the PDF, its name, the model or the chunk settings change.
    static string Fingerprint(string path)
    {
        var settings = $"{Path.GetFileName(path)}|{Embeddings.Deployment}|{ChunkSize}|{Overlap}|";
        return Convert.ToHexString(SHA256.HashData([.. Encoding.UTF8.GetBytes(settings), .. File.ReadAllBytes(path)]));
    }

    string CachePath => Path.Combine(env.ContentRootPath, "App_Data", "manual-embeddings.json");

    Dictionary<string, List<ManualChunk>> LoadCache()
    {
        try
        {
            if (File.Exists(CachePath))
                return JsonSerializer.Deserialize<Dictionary<string, List<ManualChunk>>>(File.ReadAllText(CachePath)) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            logger.LogWarning(ex, "Cache could not be read, building it again");
        }
        return [];
    }

    void SaveCache(Dictionary<string, List<ManualChunk>> data)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            var temp = CachePath + ".tmp"; // write fully first, then swap
            File.WriteAllText(temp, JsonSerializer.Serialize(data));
            File.Move(temp, CachePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Cache could not be saved"); // search still works
        }
    }

    // Cuts one page into pieces of about 700 characters, at a space when possible.
    static IEnumerable<string> Split(string pageText)
    {
        var text = string.Join(' ', pageText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var start = 0;
        while (start < text.Length)
        {
            var end = Math.Min(start + ChunkSize, text.Length);
            if (end < text.Length)
            {
                var space = text.LastIndexOf(' ', end - 1, ChunkSize / 2);
                if (space > start) end = space;
            }
            yield return text[start..end].Trim();
            if (end == text.Length) yield break;
            start = end - Overlap;
        }
    }
}

// Shared by product search (Day 6) and manual search (Day 8).
static class Embeddings
{
    public const string Deployment = "text-embedding-3-small"; // your deployment name

    // Text -> list of numbers that represents its meaning.
    public static async Task<float[][]> CreateAsync(
        IEnumerable<string> texts, IHttpClientFactory factory, CancellationToken ct)
    {
        var input = texts.ToArray();
        using var response = await factory.CreateClient("ai")
            .PostAsJsonAsync("embeddings", new { model = Deployment, input }, ct);
        response.EnsureSuccessStatusCode();

        var result = await response.Content.ReadFromJsonAsync<EmbeddingResult>(ct);
        if (result?.Data?.Count != input.Length)
            throw new InvalidOperationException("Unexpected embedding reply.");
        return result.Data.OrderBy(d => d.Index).Select(d => d.Embedding).ToArray();
    }

    // Cosine similarity: near 1 = same meaning, near 0 = unrelated.
    public static double Similarity(float[] a, float[] b)
    {
        double dot = 0, lengthA = 0, lengthB = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            lengthA += a[i] * a[i];
            lengthB += b[i] * b[i];
        }
        return dot / (Math.Sqrt(lengthA) * Math.Sqrt(lengthB));
    }
}

record EmbeddingResult(List<EmbeddingItem>? Data);
record EmbeddingItem(int Index, float[] Embedding);