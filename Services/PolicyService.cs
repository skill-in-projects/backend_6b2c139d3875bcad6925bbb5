using Backend.Models;
using Npgsql;
using Pgvector;

namespace Backend.Services;

/// <summary>
/// Policy documents and their chunks in PostgreSQL. A chunk is one piece of a document, saved with its embedding (its vector).
/// </summary>
public class PolicyService(NpgsqlDataSource dataSource)
{
    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS policy_documents (
            id SERIAL PRIMARY KEY,
            title TEXT NOT NULL,
            body TEXT NOT NULL,
            created_at TIMESTAMPTZ NOT NULL DEFAULT now()
        );
        CREATE TABLE IF NOT EXISTS policy_chunks (
            id SERIAL PRIMARY KEY,
            document_id INT NOT NULL REFERENCES policy_documents(id) ON DELETE CASCADE,
            chunk_number INT NOT NULL,
            chunk_text TEXT NOT NULL,
            embedding vector(768) NOT NULL
        );
        CREATE INDEX IF NOT EXISTS policy_chunks_embedding_idx ON policy_chunks USING hnsw (embedding vector_cosine_ops);
        CREATE TABLE IF NOT EXISTS search_runs (
            id SERIAL PRIMARY KEY,
            run_no INT NOT NULL,
            asked_at TIMESTAMPTZ NOT NULL DEFAULT now(),
            question TEXT NOT NULL,
            best_score DOUBLE PRECISION NOT NULL,
            no_source BOOLEAN NOT NULL,
            candidates JSONB NOT NULL
        );
        """;

    /// <summary>How many nearest chunks are looked at for one question.</summary>
    public const int CandidateCount = 3;

    /// <summary>A chunk counts as a source only when its similarity is at least this score.</summary>
    public const double MinScore = 0.5;

    private static readonly string[] PracticeQuestions =
    [
        "Can a customer return a gift card?",
        "How fast is a refund paid?",
        "Can a business account order an item with a 20-day supplier lead time?",
        "Can a customer return opened software?",
        "Can a customer return an item after 45 days?",
        "Do refunds for store credit go back to a card?",
        "What is the warranty on a laptop?",
        "Do you ship orders to Canada?"
    ];

    private static readonly (string Title, string Body)[] PracticeData =
    [
        ("Returns Policy v3", string.Join("\n", new[]
        {
            "R1: Customers may return any item within 30 days of delivery for a full refund to the original payment method.",
            "R2: This does not apply to the items listed below.",
            "R3: Opened software, gift cards, and custom-cut cables.",
            "R4: Refunds are issued within 5 business days after the warehouse confirms the item is back in stock.",
            "R5: For orders paid with store credit, refunds go back as store credit."
        })),
        ("Backorder Policy", string.Join("\n", new[]
        {
            "B1: Backorder rules",
            "B2: When stock for a SKU reaches zero, new orders for it are accepted as backorders only if the supplier lead time is under 14 days.",
            "B3: Otherwise the product page shows 'Out of stock' and checkout is blocked.",
            "B4: Exception: orders from business accounts are always accepted as backorders, whatever the lead time."
        }))
    ];

    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private bool _schemaReady;

    public async Task<List<PolicyDocumentDto>> ListDocumentsAsync()
    {
        await EnsureSchemaAsync();
        var documents = new Dictionary<int, PolicyDocumentDto>();

        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT d.id, d.title, c.id, c.chunk_number, c.chunk_text
            FROM policy_documents d
            LEFT JOIN policy_chunks c ON c.document_id = d.id
            ORDER BY d.id, c.chunk_number
            """, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var documentId = reader.GetInt32(0);
            if (!documents.TryGetValue(documentId, out var document))
            {
                document = new PolicyDocumentDto(documentId, reader.GetString(1), []);
                documents[documentId] = document;
            }
            if (!reader.IsDBNull(2))
                document.Chunks.Add(new PolicyChunkDto(reader.GetInt32(2), reader.GetInt32(3), reader.GetString(4)));
        }
        return documents.Values.OrderBy(document => document.Id).ToList();
    }

    public async Task<int> AddDocumentAsync(string title, string body)
    {
        await EnsureSchemaAsync();
        var texts = SplitIntoChunks(body);
        var vectors = await PolicyEmbedder.EmbedDocumentsAsync(texts);

        await using var conn = await dataSource.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using var insert = new NpgsqlCommand(
            "INSERT INTO policy_documents (title, body) VALUES (@title, @body) RETURNING id", conn, tx);
        insert.Parameters.AddWithValue("title", title);
        insert.Parameters.AddWithValue("body", body);
        var documentId = (int)(await insert.ExecuteScalarAsync())!;

        await WriteChunksAsync(conn, tx, documentId, texts, vectors);
        await tx.CommitAsync();
        return documentId;
    }

    /// <summary>Saves the practice documents that are not in the library yet.</summary>
    public async Task AddPracticeDataAsync()
    {
        await EnsureSchemaAsync();
        foreach (var (title, body) in PracticeData)
        {
            if (await TitleExistsAsync(title)) continue;
            await AddDocumentAsync(title, body);
        }
    }

    /// <summary>Rebuilds a document's chunks from its text with the current splitting rule, and makes their vectors again.</summary>
    public async Task<bool> ResplitAsync(int documentId)
    {
        await EnsureSchemaAsync();
        var body = await FindBodyAsync(documentId);
        if (body is null) return false;

        var texts = SplitIntoChunks(body);
        var vectors = await PolicyEmbedder.EmbedDocumentsAsync(texts);

        await using var conn = await dataSource.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var delete = new NpgsqlCommand("DELETE FROM policy_chunks WHERE document_id = @id", conn, tx))
        {
            delete.Parameters.AddWithValue("id", documentId);
            await delete.ExecuteNonQueryAsync();
        }
        await WriteChunksAsync(conn, tx, documentId, texts, vectors);
        await tx.CommitAsync();
        return true;
    }

    /// <summary>The nearest chunks to the question, with the source rule applied. Sources are the candidates at or above MinScore.</summary>
    public async Task<AskResultDto> AskAsync(string question)
    {
        await EnsureSchemaAsync();
        var candidates = await NearestAsync(new Vector(await PolicyEmbedder.EmbedQueryAsync(question)));
        return new AskResultDto(question, !candidates.Any(hit => hit.IsSource), candidates);
    }

    /// <summary>Runs the practice questions and saves each answer in search_runs under one run number.</summary>
    public async Task<TestSetRunDto> RunTestSetAsync()
    {
        await EnsureSchemaAsync();
        var results = new List<AskResultDto>();
        foreach (var question in PracticeQuestions)
            results.Add(await AskAsync(question));

        await using var conn = await dataSource.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        int runNo;
        await using (var next = new NpgsqlCommand("SELECT COALESCE(MAX(run_no), 0) + 1 FROM search_runs", conn, tx))
        {
            runNo = (int)(await next.ExecuteScalarAsync())!;
        }
        foreach (var result in results)
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO search_runs (run_no, question, best_score, no_source, candidates)
                VALUES (@run, @question, @best, @none, @candidates::jsonb)
                """, conn, tx);
            insert.Parameters.AddWithValue("run", runNo);
            insert.Parameters.AddWithValue("question", result.Question);
            insert.Parameters.AddWithValue("best", result.Candidates.Max(hit => hit.Score));
            insert.Parameters.AddWithValue("none", result.NoSource);
            insert.Parameters.AddWithValue("candidates", System.Text.Json.JsonSerializer.Serialize(result.Candidates));
            await insert.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
        return new TestSetRunDto(runNo, results);
    }

    /// <summary>The CandidateCount chunks nearest to the vector, by cosine distance; score is the similarity (1 is identical).</summary>
    private async Task<List<SearchHitDto>> NearestAsync(Vector query)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT c.id, c.document_id, d.title, c.chunk_number, c.chunk_text, 1 - (c.embedding <=> @query) AS score
            FROM policy_chunks c
            JOIN policy_documents d ON d.id = c.document_id
            ORDER BY c.embedding <=> @query
            LIMIT @count
            """, conn);
        cmd.Parameters.AddWithValue("query", query);
        cmd.Parameters.AddWithValue("count", CandidateCount);

        var hits = new List<SearchHitDto>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var score = reader.GetDouble(5);
            hits.Add(new SearchHitDto(
                reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2),
                reader.GetInt32(3), reader.GetString(4), score, score >= MinScore));
        }
        return hits;
    }

    /// <summary>The splitting rule for now: one chunk per non-empty line (paragraph).</summary>
    private static List<string> SplitIntoChunks(string body) =>
        body.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToList();

    private static async Task WriteChunksAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, int documentId, IReadOnlyList<string> texts, IReadOnlyList<float[]> vectors)
    {
        for (var i = 0; i < texts.Count; i++)
        {
            await using var insert = new NpgsqlCommand(
                "INSERT INTO policy_chunks (document_id, chunk_number, chunk_text, embedding) VALUES (@doc, @no, @text, @embedding)",
                conn, tx);
            insert.Parameters.AddWithValue("doc", documentId);
            insert.Parameters.AddWithValue("no", i + 1);
            insert.Parameters.AddWithValue("text", texts[i]);
            insert.Parameters.AddWithValue("embedding", new Vector(vectors[i]));
            await insert.ExecuteNonQueryAsync();
        }
    }

    private async Task<string?> FindBodyAsync(int documentId)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT body FROM policy_documents WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("id", documentId);
        return (string?)await cmd.ExecuteScalarAsync();
    }

    private async Task<bool> TitleExistsAsync(string title)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM policy_documents WHERE title = @title)", conn);
        cmd.Parameters.AddWithValue("title", title);
        return (bool)(await cmd.ExecuteScalarAsync())!;
    }

    /// <summary>Creates the tables and the vector index once per running app (the index is made on an empty or small table).</summary>
    private async Task EnsureSchemaAsync()
    {
        if (_schemaReady) return;
        await _schemaLock.WaitAsync();
        try
        {
            if (_schemaReady) return;
            await using var conn = await dataSource.OpenConnectionAsync();
            await using var cmd = new NpgsqlCommand(SchemaSql, conn);
            await cmd.ExecuteNonQueryAsync();
            _schemaReady = true;
        }
        finally
        {
            _schemaLock.Release();
        }
    }
}
