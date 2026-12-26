using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

// One small piece of a manual, with the place it came from.
record ManualChunk(string File, int Page, string Text);

class ManualSearchException(Exception inner) : Exception("Manual search failed", inner);

// Reads PDF files from the "manuals" folder and searches them by meaning.
// Day 11: chunks and embeddings live in Azure SQL (table dbo.ManualChunk).
// Day 12: hybrid search (meaning + words), and repeated headers and footers are removed.
class ManualSearch(
    IHttpClientFactory factory, IWebHostEnvironment env, IConfiguration config, ILogger<ManualSearch> logger)
{
    const int ChunkSize = 700; // characters
    const int Overlap = 120;   // repeated text, so a sentence cut at the edge is not lost
    const int BatchSize = 32;  // chunks sent to the embedding model in one call
    const double MinScore = 0.25; // tune this by looking at the scores in the log
    const double MinScoreWithWords = 0.15;

    readonly SemaphoreSlim gate = new(1, 1);
    bool synced; // the folder is compared with the database once per app start

    // files = null searches every manual, otherwise only the given ones.
    public async Task<List<ManualChunk>> SearchAsync(string question, List<string>? files, CancellationToken ct)
    {
        if (files is { Count: 0 }) return []; // this product has no manual

        try
        {
            await SyncAsync(ct);
            var vector = (await Embeddings.CreateAsync([question], factory, ct))[0];

            await using var connection = await OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DECLARE @q VECTOR(1536) = CAST(@vector AS VECTOR(1536));

                WITH Allowed AS
                (
                    SELECT ChunkId, FileName, PageNumber, ChunkText,
                           1 - VECTOR_DISTANCE('cosine', Embedding, @q) AS Score
                    FROM dbo.ManualChunk
                    WHERE @files IS NULL
                       OR FileName IN (SELECT value COLLATE DATABASE_DEFAULT FROM OPENJSON(@files))
                ),
                ByMeaning AS
                (
                    SELECT TOP (20) ChunkId, ROW_NUMBER() OVER (ORDER BY Score DESC) AS Place
                    FROM Allowed ORDER BY Score DESC
                ),
                ByWords AS
                (
                    SELECT TOP (20) a.ChunkId, ROW_NUMBER() OVER (ORDER BY f.[RANK] DESC) AS Place
                    FROM FREETEXTTABLE(dbo.ManualChunk, ChunkText, @text) f
                    JOIN Allowed a ON a.ChunkId = f.[KEY]
                    ORDER BY f.[RANK] DESC
                )
                SELECT TOP (3) a.FileName, a.PageNumber, a.ChunkText, a.Score,
                       CAST(ISNULL(w.Place, 0) AS INT) AS WordPlace
                FROM Allowed a
                LEFT JOIN ByMeaning m ON m.ChunkId = a.ChunkId
                LEFT JOIN ByWords   w ON w.ChunkId = a.ChunkId
                WHERE m.ChunkId IS NOT NULL OR w.ChunkId IS NOT NULL
                -- Reciprocal Rank Fusion: a good place in both lists wins
                ORDER BY ISNULL(1.0 / (60 + m.Place), 0) + ISNULL(1.0 / (60 + w.Place), 0) DESC, a.Score DESC;
                """;
            command.Parameters.AddWithValue("@vector", JsonSerializer.Serialize(vector));
            command.Parameters.AddWithValue("@text", question);
            command.Parameters.AddWithValue("@files", files is null ? DBNull.Value : JsonSerializer.Serialize(files));

            var pages = new List<ManualChunk>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var chunk = new ManualChunk(reader.GetString(0), reader.GetInt32(1), reader.GetString(2));
                var score = reader.GetDouble(3);
                var wordPlace = reader.GetInt32(4); // 0 = no word matched
                logger.LogInformation("Manual score {Score:F2}, word place {Place}: {File} page {Page}",
                    score, wordPlace, chunk.File, chunk.Page);

                // The best word match may pass with a lower meaning score (part numbers, error codes).
                if (score >= MinScore || (wordPlace == 1 && score >= MinScoreWithWords)) pages.Add(chunk);
            }
            return pages;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Manual search failed");
            throw new ManualSearchException(ex); // "search is broken" must not look like "nothing found"
        }
    }

    // Makes the database match the "manuals" folder. Only new or changed PDFs are embedded.
    async Task SyncAsync(CancellationToken ct)
    {
        if (synced) return;

        await gate.WaitAsync(ct); // two users at once must not do this twice
        try
        {
            if (synced) return;

            var folder = Path.Combine(env.ContentRootPath, "manuals");
            var paths = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.pdf") : [];
            var saved = await GetSavedHashesAsync(ct);

            foreach (var path in paths)
            {
                var file = Path.GetFileName(path);
                var hash = Fingerprint(path);
                if (saved.Contains(hash))
                {
                    logger.LogInformation("{File}: already in the database", file);
                    continue;
                }

                var pieces = ReadPdf(path);
                if (pieces.Count == 0) continue;

                var vectors = new List<float[]>();
                foreach (var batch in pieces.Chunk(BatchSize))
                    vectors.AddRange(await Embeddings.CreateAsync(batch.Select(p => p.Text), factory, ct));

                await SaveAsync(file, hash, pieces, vectors, ct);
                logger.LogInformation("{File}: {Count} chunks saved", file, pieces.Count);
            }

            synced = true;
        }
        finally
        {
            gate.Release();
        }
    }

    async Task<HashSet<string>> GetSavedHashesAsync(CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT PdfHash FROM dbo.ManualChunk;";

        var hashes = new HashSet<string>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) hashes.Add(reader.GetString(0));
        return hashes;
    }

    // Replaces all rows of one PDF. The transaction means: everything is saved, or nothing.
    async Task SaveAsync(
        string file, string hash, List<(int Page, string Text)> pieces, List<float[]> vectors, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);

        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM dbo.ManualChunk WHERE FileName = @file;";
            delete.Parameters.AddWithValue("@file", file);
            await delete.ExecuteNonQueryAsync(ct);
        }

        for (var i = 0; i < pieces.Count; i++)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO dbo.ManualChunk (PdfHash, FileName, PageNumber, ChunkText, Embedding)
                VALUES (@hash, @file, @page, @text, CAST(@vector AS VECTOR(1536)));
                """;
            insert.Parameters.AddWithValue("@hash", hash);
            insert.Parameters.AddWithValue("@file", file);
            insert.Parameters.AddWithValue("@page", pieces[i].Page);
            insert.Parameters.AddWithValue("@text", pieces[i].Text);
            insert.Parameters.AddWithValue("@vector", JsonSerializer.Serialize(vectors[i]));
            await insert.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
    }

    // The free database pauses when idle and needs some time to wake up, so try a few times.
    async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var text = config.GetConnectionString("ManualDb")
            ?? throw new InvalidOperationException("Missing setting: ConnectionStrings:ManualDb");

        for (var attempt = 1; ; attempt++)
        {
            var connection = new SqlConnection(text);
            try
            {
                await connection.OpenAsync(ct);
                return connection;
            }
            catch (SqlException ex) when (attempt < 6 && ex.Number is (40613 or 40197 or 40501))
            {
                await connection.DisposeAsync();
                logger.LogInformation("Database is waking up, attempt {Attempt}", attempt);
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }
    }

    List<(int Page, string Text)> ReadPdf(string path)
    {
        var file = Path.GetFileName(path);
        var pieces = new List<(int, string)>();
        try
        {
            using var pdf = PdfDocument.Open(path);
            var pages = pdf.GetPages().Select(p => (p.Number, Text: ContentOrderTextExtractor.GetText(p))).ToList();
            foreach (var (number, text) in RemoveRepeatedLines(pages))
                foreach (var piece in Split(text))
                    pieces.Add((number, piece));
        }
        catch (Exception ex) // one broken PDF must not stop the others
        {
            logger.LogError(ex, "Could not read {File}", file);
            return [];
        }

        if (pieces.Count == 0)
            logger.LogWarning("{File} has no text. It may be a scanned PDF.", file);
        return pieces;
    }

    // Changes when the PDF, its name, the model or the chunk settings change.
    static string Fingerprint(string path)
    {
        var settings = $"{Path.GetFileName(path)}|{Embeddings.Deployment}|{ChunkSize}|{Overlap}|clean-v1|";
        return Convert.ToHexString(SHA256.HashData([.. Encoding.UTF8.GetBytes(settings), .. File.ReadAllBytes(path)]));
    }

    // Drops lines that appear on most pages, such as "Page 4" or a copyright line.
    // Digits are ignored in the comparison, so "Page 4" and "Page 5" count as the same line.
    static List<(int Number, string Text)> RemoveRepeatedLines(List<(int Number, string Text)> pages)
    {
        static string Key(string line) => Regex.Replace(line.Trim(), @"\d+", "#");
        static string[] Lines(string text) => text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        var limit = Math.Max(3, pages.Count * 0.6);
        var repeated = pages
            .SelectMany(p => Lines(p.Text).Select(Key).Distinct())
            .GroupBy(key => key)
            .Where(g => g.Count() >= limit)
            .Select(g => g.Key)
            .ToHashSet();

        return pages
            .Select(p => (p.Number, string.Join('\n', Lines(p.Text).Where(line => !repeated.Contains(Key(line))))))
            .ToList();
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
    public static string Deployment { get; set; } = "text-embedding-3-small"; // Program.cs sets the real name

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