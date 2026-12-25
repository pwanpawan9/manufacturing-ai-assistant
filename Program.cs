using System.Text.Json;
using System.Text.Json.Serialization;

const string SystemPrompt =
    "You are a maintenance expert for manufacturing teams. " +
    "Reply in simple Hinglish using Roman script. " +
    "Use at most 3 short bullet points and no headings. " +
    "If you are not sure, say you don't know.";

var builder = WebApplication.CreateBuilder(args);

// Values come from user-secrets or environment variables, never from source code.
var endpoint = GetSetting("AzureOpenAI:Endpoint").TrimEnd('/');
var apiKey = GetSetting("AzureOpenAI:ApiKey");
var deployment = GetSetting("AzureOpenAI:Deployment"); // your deployment name

builder.Services.AddHttpClient("ai", client =>
{
    client.BaseAddress = new Uri($"{endpoint}/openai/v1/");
    client.DefaultRequestHeaders.Add("api-key", apiKey);
    client.Timeout = TimeSpan.FromSeconds(60);
});

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.MapPost("/ask", async (
    AskRequest request, IHttpClientFactory factory, ILogger<Program> logger, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Question) || request.Question.Length > 2000)
        return Results.BadRequest(new { error = "Question must be 1 to 2000 characters." });

    var body = new
    {
        model = deployment,
        messages = new[]
        {
            new { role = "system", content = SystemPrompt },
            new { role = "user", content = request.Question }
        }
    };

    try
    {
        using var response = await factory.CreateClient("ai")
            .PostAsJsonAsync("chat/completions", body, ct);

        if (!response.IsSuccessStatusCode)
        {
            logger.LogError("Azure OpenAI returned {Status}: {Body}",
                (int)response.StatusCode, await response.Content.ReadAsStringAsync(ct));
            return AiFailed();
        }

        var result = await response.Content.ReadFromJsonAsync<ChatResult>(ct);
        return Results.Ok(new AskResponse(
            result?.Choices?.FirstOrDefault()?.Message?.Content ?? "",
            result?.Usage?.InputTokens ?? 0,
            result?.Usage?.OutputTokens ?? 0));
    }
    // Network failure, timeout or an unreadable reply (but not the caller cancelling).
    catch (Exception ex) when (
        ex is HttpRequestException or JsonException
        || (ex is TaskCanceledException && !ct.IsCancellationRequested))
    {
        logger.LogError(ex, "Azure OpenAI call failed");
        return AiFailed();
    }
});

app.Run();

static IResult AiFailed() => Results.Problem("The AI service call failed.", statusCode: 502);

string GetSetting(string key) =>
    builder.Configuration[key] is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"Missing setting: {key}");

record AskRequest(string? Question);
record AskResponse(string Answer, int InputTokens, int OutputTokens);

// Only the parts of the Azure OpenAI reply that we use.
record ChatResult(List<ChatChoice>? Choices, ChatUsage? Usage);
record ChatChoice(ChatReply? Message);
record ChatReply(string? Content);
record ChatUsage(
    [property: JsonPropertyName("prompt_tokens")] int InputTokens,
    [property: JsonPropertyName("completion_tokens")] int OutputTokens);