using System.Text.Json;
using DocAI.Api.Models;
using Microsoft.Extensions.AI;

public class DocumentChunkService
{
    private const string OnnxEmbeddingModel = "all-MiniLM-L6-v2";
    private const string HashedEmbeddingModel = "hashed-256";
    private static readonly SemaphoreSlim FileLock = new(1, 1);
    private readonly string _indexFilePath;
    private readonly IEmbeddingGenerator<string, Embedding<float>>? _embeddingGenerator;
    private readonly ILogger<DocumentChunkService> _logger;

    public DocumentChunkService(
        IWebHostEnvironment environment,
        ILogger<DocumentChunkService> logger,
        IEmbeddingGenerator<string, Embedding<float>>? embeddingGenerator = null)
    {
        var appDataPath = Path.Combine(environment.ContentRootPath, "App_Data");
        Directory.CreateDirectory(appDataPath);
        _indexFilePath = Path.Combine(appDataPath, "document-chunks.json");
        _embeddingGenerator = embeddingGenerator;
        _logger = logger;
    }

    public async Task StoreDocumentChunksAsync(Document document, string extractedText)
    {
        var chunksToStore = await CreateChunksAsync(document, extractedText);

        await FileLock.WaitAsync();
        try
        {
            var allChunks = await LoadChunksUnsafeAsync();
            allChunks.RemoveAll(chunk => chunk.DocumentId == document.Id);
            allChunks.AddRange(chunksToStore);
            await SaveChunksUnsafeAsync(allChunks);
        }
        finally
        {
            FileLock.Release();
        }
    }

    public async Task DeleteDocumentChunksAsync(Guid documentId)
    {
        await FileLock.WaitAsync();
        try
        {
            var allChunks = await LoadChunksUnsafeAsync();
            var removed = allChunks.RemoveAll(chunk => chunk.DocumentId == documentId);
            if (removed > 0)
            {
                await SaveChunksUnsafeAsync(allChunks);
            }
        }
        finally
        {
            FileLock.Release();
        }
    }

    public async Task RebuildIndexAsync(IEnumerable<Document> documents)
    {
        var allChunks = new List<DocumentChunk>();
        foreach (var document in documents)
        {
            if (string.IsNullOrWhiteSpace(document.ExtractedText))
            {
                continue;
            }

            var chunks = await CreateChunksAsync(document, document.ExtractedText);
            allChunks.AddRange(chunks);
        }

        await FileLock.WaitAsync();
        try
        {
            await SaveChunksUnsafeAsync(allChunks);
        }
        finally
        {
            FileLock.Release();
        }
    }

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(
        Guid userId, string query, IReadOnlyCollection<Guid>? documentIds = null, int top = 5)
    {
        var restrictToDocuments = documentIds is { Count: > 0 };
        var (queryEmbedding, queryModel) = await GetEmbeddingAsync(query);
        if (queryEmbedding.Length == 0 || queryEmbedding.All(value => value == 0))
        {
            return Array.Empty<SearchResult>();
        }

        var hashedQueryEmbedding = queryModel == HashedEmbeddingModel ? queryEmbedding : BuildHashedEmbedding(query);

        await FileLock.WaitAsync();
        try
        {
            var chunks = await LoadChunksUnsafeAsync();
            return chunks
                .Where(chunk => chunk.UserId == userId &&
                    (!restrictToDocuments || documentIds!.Contains(chunk.DocumentId)))
                .Select(chunk => new SearchResult
                {
                    DocumentId = chunk.DocumentId,
                    FileName = chunk.FileName,
                    ChunkIndex = chunk.ChunkIndex,
                    Text = chunk.Text,
                    Score = ScoreChunk(queryEmbedding, queryModel, hashedQueryEmbedding, chunk, query)
                })
                // Documents the user picked explicitly are always considered, however weak the match.
                .Where(result => restrictToDocuments || result.Score > 0.1)
                .OrderByDescending(result => result.Score)
                .ThenBy(result => result.FileName)
                .ThenBy(result => result.ChunkIndex)
                .Take(top)
                .ToList();
        }
        finally
        {
            FileLock.Release();
        }
    }

    private async Task<List<DocumentChunk>> CreateChunksAsync(Document document, string extractedText)
    {
        var chunkTexts = ChunkText(extractedText).ToList();
        var chunks = new List<DocumentChunk>(chunkTexts.Count);
        for (var index = 0; index < chunkTexts.Count; index++)
        {
            var text = chunkTexts[index];
            var (embedding, embeddingModel) = await GetEmbeddingAsync(text);
            chunks.Add(new DocumentChunk
            {
                DocumentId = document.Id,
                UserId = document.UserId,
                FileName = document.FileName,
                ChunkIndex = index,
                Text = text,
                Embedding = embedding,
                EmbeddingModel = embeddingModel,
                CreatedAtUtc = DateTime.UtcNow
            });
        }

        return chunks;
    }

    private async Task<(float[] Vector, string Model)> GetEmbeddingAsync(string text)
    {
        if (_embeddingGenerator != null)
        {
            try
            {
                var vector = await _embeddingGenerator.GenerateVectorAsync(text);
                return (vector.ToArray(), OnnxEmbeddingModel);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "ONNX embedding failed. Using hashed fallback embedding.");
            }
        }

        return (BuildHashedEmbedding(text), HashedEmbeddingModel);
    }

    private static IEnumerable<string> ChunkText(string text, int chunkSize = 1200, int overlap = 200)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            yield break;
        }

        var normalizedText = text.Replace("\r\n", "\n");
        var start = 0;

        while (start < normalizedText.Length)
        {
            var length = Math.Min(chunkSize, normalizedText.Length - start);
            yield return normalizedText.Substring(start, length).Trim();

            if (start + length >= normalizedText.Length)
            {
                yield break;
            }

            start += Math.Max(1, chunkSize - overlap);
        }
    }

    private static IEnumerable<string> Tokenize(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Array.Empty<string>();
        }

        var tokens = new List<string>();
        foreach (var token in text.Split(
                     new[] { ' ', '\t', '\r', '\n', '.', ',', ';', ':', '!', '?', '(', ')', '[', ']', '{', '}', '"', '\'' },
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var normalized = new string(token.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
            if (normalized.Length >= 3)
            {
                tokens.Add(normalized);
            }
        }

        return tokens;
    }

    private static float[] BuildHashedEmbedding(string text, int dimensions = 256)
    {
        var vector = new float[dimensions];
        var tokens = Tokenize(text).ToList();

        for (var i = 0; i < tokens.Count; i++)
        {
            AddHashedToken(vector, tokens[i]);
            if (i + 1 < tokens.Count)
            {
                AddHashedToken(vector, $"{tokens[i]}_{tokens[i + 1]}");
            }
        }

        Normalize(vector);
        return vector;
    }

    private static void AddHashedToken(float[] vector, string token)
    {
        unchecked
        {
            var hash = 2166136261u;
            foreach (var ch in token)
            {
                hash ^= ch;
                hash *= 16777619;
            }

            var index = (int)(hash % (uint)vector.Length);
            vector[index] += 1f;
        }
    }

    private static void Normalize(float[] vector)
    {
        var magnitude = MathF.Sqrt(vector.Sum(value => value * value));
        if (magnitude <= 0)
        {
            return;
        }

        for (var i = 0; i < vector.Length; i++)
        {
            vector[i] /= magnitude;
        }
    }

    private static double ScoreChunk(
        float[] queryEmbedding, string queryModel, float[] hashedQueryEmbedding, DocumentChunk chunk, string query)
    {
        // Vectors from different models are not comparable, so mismatches are scored with the hashed embedding.
        var cosine = chunk.EmbeddingModel == queryModel && chunk.Embedding is { Length: > 0 }
            ? CosineSimilarity(queryEmbedding, chunk.Embedding)
            : CosineSimilarity(hashedQueryEmbedding, BuildHashedEmbedding(chunk.Text));
        var chunkTokens = Tokenize(chunk.Text).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var queryTokens = Tokenize(query).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var overlapBoost = queryTokens.Count(token => chunkTokens.Contains(token)) * 0.03;
        var phraseBoost = chunk.Text.Contains(query, StringComparison.OrdinalIgnoreCase) ? 0.2 : 0;
        return cosine + overlapBoost + phraseBoost;
    }

    private static double CosineSimilarity(float[] left, float[] right)
    {
        var length = Math.Min(left.Length, right.Length);
        double dot = 0;
        double leftMagnitude = 0;
        double rightMagnitude = 0;

        for (var i = 0; i < length; i++)
        {
            dot += left[i] * right[i];
            leftMagnitude += left[i] * left[i];
            rightMagnitude += right[i] * right[i];
        }

        if (leftMagnitude <= 0 || rightMagnitude <= 0)
        {
            return 0;
        }

        return dot / (Math.Sqrt(leftMagnitude) * Math.Sqrt(rightMagnitude));
    }

    private async Task<List<DocumentChunk>> LoadChunksUnsafeAsync()
    {
        if (!File.Exists(_indexFilePath))
        {
            return new List<DocumentChunk>();
        }

        await using var stream = File.Open(_indexFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var chunks = await JsonSerializer.DeserializeAsync<List<DocumentChunk>>(stream);
        return chunks ?? new List<DocumentChunk>();
    }

    private async Task SaveChunksUnsafeAsync(List<DocumentChunk> chunks)
    {
        await using var stream = File.Open(_indexFilePath, FileMode.Create, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(stream, chunks, new JsonSerializerOptions { WriteIndented = true });
    }
}
