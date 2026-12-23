namespace Backend.Models;

public record AddDocumentRequest(string Title, string Body);

public record SearchRequest(string Query);

public record PolicyDocumentDto(int Id, string Title, List<PolicyChunkDto> Chunks);

public record PolicyChunkDto(int Id, int Number, string Text);

public record SearchHitDto(int ChunkId, int DocumentId, string DocumentTitle, int Number, string Text, double Score, bool IsSource);

public record AskResultDto(string Question, bool NoSource, List<SearchHitDto> Candidates);

public record TestSetRunDto(int RunNo, List<AskResultDto> Results);
