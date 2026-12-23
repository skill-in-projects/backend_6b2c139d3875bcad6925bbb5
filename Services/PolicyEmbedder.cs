using System.Text.Json;
using System.Text.Json.Nodes;

namespace Backend.Services;

/// <summary>
/// Makes embeddings (lists of numbers that place texts with similar meaning close together) through GoogleGateway.
/// Every vector has 768 numbers, the size the policy_chunks table stores.
/// </summary>
public static class PolicyEmbedder
{
    public const int Dimensions = 768;

    private const string BatchPath = "/v1beta/models/gemini-embedding-001:batchEmbedContents";
    private const string SinglePath = "/v1beta/models/gemini-embedding-001:embedContent";

    /// <summary>Vectors for saved texts, at most 100 per call.</summary>
    public static async Task<List<float[]>> EmbedDocumentsAsync(IReadOnlyList<string> texts)
    {
        var vectors = new List<float[]>();
        for (var start = 0; start < texts.Count; start += 100)
        {
            var requests = texts.Skip(start).Take(100).Select(text => new
            {
                model = "models/gemini-embedding-001",
                content = new { parts = new[] { new { text } } },
                taskType = "RETRIEVAL_DOCUMENT",
                outputDimensionality = Dimensions
            });
            var answer = await PostAsync(BatchPath, JsonSerializer.Serialize(new { requests }));
            vectors.AddRange(answer["embeddings"]!.AsArray().Select(item => ReadValues(item!)));
        }
        return vectors;
    }

    /// <summary>The vector for one search question.</summary>
    public static async Task<float[]> EmbedQueryAsync(string text)
    {
        var json = JsonSerializer.Serialize(new
        {
            content = new { parts = new[] { new { text } } },
            taskType = "RETRIEVAL_QUERY",
            outputDimensionality = Dimensions
        });
        var answer = await PostAsync(SinglePath, json);
        return ReadValues(answer["embedding"]!);
    }

    private static async Task<JsonNode> PostAsync(string path, string json)
    {
        if (!GoogleGateway.IsConfigured)
            throw new PolicyUnavailableException("ai_unavailable", "Search by meaning is unavailable right now. Try again later.");

        using var response = await GoogleGateway.PostJsonAsync("gemini", path, json);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw Unavailable(body);
        return JsonNode.Parse(body)!;
    }

    private static PolicyUnavailableException Unavailable(string body)
    {
        string? code = null;
        try
        {
            code = JsonNode.Parse(body)?["code"]?.GetValue<string>();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Not a JSON answer from the platform: treat it as a plain outage
        }

        var message = code switch
        {
            "out_of_credits" => "Search by meaning is paused: this project is out of credits. It needs credits or an own integration.",
            "daily_credit_limit" or "daily_call_limit" or "run_call_limit" => "Search by meaning has reached today's limit. Try again tomorrow.",
            _ => "Search by meaning is unavailable right now. Try again later."
        };
        return new PolicyUnavailableException(code ?? "ai_unavailable", message);
    }

    private static float[] ReadValues(JsonNode node) =>
        node["values"]!.AsArray().Select(value => value!.GetValue<float>()).ToArray();
}

/// <summary>The embedding service refused or failed; the message is safe to show to the user.</summary>
public class PolicyUnavailableException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
