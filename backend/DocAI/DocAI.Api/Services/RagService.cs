using DocAI.Api.Models;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Connectors.OpenAI;

public class RagService
{
    private const string AnswerPrompt = """
        You are a precise assistant that answers questions about the user's uploaded documents.
        Guidelines:
        1. Base your answer strictly on the provided document context. Never guess or invent details.
        2. Return names, amounts, dates and durations exactly as written in, or derivable from, the context, including currency and units.
        3. If the answer is not in the document context, say so clearly.
        4. Use the earlier conversation only to understand what the user is referring to.
        5. Keep the answer concise (1-3 clear sentences) and factual.
        """;

    private const string RewritePrompt = """
        Rewrite the user's latest question as one standalone search query for a document search engine.
        Resolve pronouns and references using the earlier conversation. Reply with the query only.
        """;

    private const string UnavailableAnswer = "The AI service is currently unavailable. Please try again in a moment.";
    private const int MaxHistoryTurns = 6;

    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(25);
    private static readonly OpenAIPromptExecutionSettings AnswerSettings = new() { Temperature = 0.2, MaxTokens = 350 };
    private static readonly OpenAIPromptExecutionSettings RewriteSettings = new() { Temperature = 0, MaxTokens = 200 };

    private readonly DocumentChunkService _chunkService;
    private readonly IChatCompletionService _chatService;
    private readonly ILogger<RagService> _logger;

    public RagService(
        DocumentChunkService chunkService,
        IChatCompletionService chatService,
        ILogger<RagService> logger)
    {
        _chunkService = chunkService;
        _chatService = chatService;
        _logger = logger;
    }

    public async Task<AskResponse> AskAsync(Guid userId, AskRequest request)
    {
        using var timeout = new CancellationTokenSource(AnswerTimeout);
        var history = (request.History ?? [])
            .Where(turn => !string.IsNullOrWhiteSpace(turn.Content))
            .TakeLast(MaxHistoryTurns)
            .ToList();

        var searchQuery = await BuildSearchQueryAsync(history, request.Query, timeout.Token);
        var sources = await _chunkService.SearchAsync(userId, searchQuery, request.DocumentIds, top: 5);

        var chat = CreateChat(AnswerPrompt, history);
        chat.AddUserMessage(BuildUserPrompt(request.Query, sources, userSelectedDocuments: request.DocumentIds is { Count: > 0 }));

        return new AskResponse
        {
            Answer = await CompleteAsync(chat, AnswerSettings, timeout.Token) ?? UnavailableAnswer,
            Sources = sources
        };
    }

    // A follow-up such as "and who signed it?" retrieves poorly on its own, so it is rewritten using the conversation.
    private async Task<string> BuildSearchQueryAsync(List<ChatTurn> history, string query, CancellationToken cancellationToken)
    {
        if (history.Count == 0)
        {
            return query;
        }

        var chat = CreateChat(RewritePrompt, history);
        chat.AddUserMessage($"Latest question: {query}");
        return await CompleteAsync(chat, RewriteSettings, cancellationToken) ?? query;
    }

    private static ChatHistory CreateChat(string systemPrompt, List<ChatTurn> history)
    {
        var chat = new ChatHistory(systemPrompt);
        foreach (var turn in history)
        {
            if (string.Equals(turn.Role, "assistant", StringComparison.OrdinalIgnoreCase))
            {
                chat.AddAssistantMessage(turn.Content);
            }
            else
            {
                chat.AddUserMessage(turn.Content);
            }
        }

        return chat;
    }

    private async Task<string?> CompleteAsync(
        ChatHistory chat, OpenAIPromptExecutionSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            var reply = await _chatService.GetChatMessageContentAsync(chat, settings, cancellationToken: cancellationToken);
            return string.IsNullOrWhiteSpace(reply.Content) ? null : reply.Content.Trim();
        }
        catch (Exception ex) when (ex is HttpOperationException or OperationCanceledException)
        {
            _logger.LogWarning(ex, "Chat completion request failed");
            return null;
        }
    }

    private static string BuildUserPrompt(string query, IReadOnlyList<SearchResult> sources, bool userSelectedDocuments)
    {
        var context = sources.Count == 0
            ? "No document context was found for this question."
            : string.Join("\n\n", sources.Select(source =>
                $"Source: {source.FileName} (chunk {source.ChunkIndex})\n{source.Text}"));

        return $"""
            Question:
            {query}

            Document context{(userSelectedDocuments ? " (the user selected these documents as the ones the question is about)" : "")}:
            {context}
            """;
    }
}
