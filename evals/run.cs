#:property PublishAot=false

// Day 10: asks the running bot every question in questions.json and checks the answers.
// Start the app first, then run:  dotnet run --file evals/run.cs
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;

Console.OutputEncoding = System.Text.Encoding.UTF8;

var url = args.Length > 0 ? args[0] : "http://localhost:5266";
var file = Path.Combine(Directory.GetCurrentDirectory(), "evals", "questions.json");
if (!File.Exists(file))
{
    Console.WriteLine("evals/questions.json not found. Run this from the AskApi folder.");
    return 2;
}

var tests = JsonSerializer.Deserialize<List<Test>>(File.ReadAllText(file), JsonSerializerOptions.Web)!;
using var http = new HttpClient { BaseAddress = new Uri(url), Timeout = TimeSpan.FromMinutes(2) };
var passed = 0;

foreach (var test in tests)
{
    var timer = Stopwatch.StartNew();
    var problems = new List<string>();
    var answer = "";
    var tokens = 0;

    try
    {
        string? conversationId = null; // every test is a new chat
        foreach (var message in test.Ask)
        {
            using var response = await http.PostAsJsonAsync("/chat", new { message, conversationId });
            response.EnsureSuccessStatusCode();
            var reply = (await response.Content.ReadFromJsonAsync<Reply>())!;
            conversationId = reply.ConversationId;
            answer = reply.Answer;
            tokens += reply.InputTokens + reply.OutputTokens;
        }

        // Each "must" group needs at least one of its words. No "mustNot" word may appear.
        foreach (var group in test.Must)
            if (!group.Any(Has)) problems.Add($"missing: {string.Join(" / ", group)}");
        foreach (var word in test.MustNot)
            if (Has(word)) problems.Add($"should not say: {word}");
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
    {
        problems.Add($"call failed: {ex.Message}");
    }

    var ok = problems.Count == 0;
    if (ok) passed++;
    Console.ForegroundColor = ok ? ConsoleColor.Green : ConsoleColor.Red;
    Console.Write(ok ? "PASS  " : "FAIL  ");
    Console.ResetColor();
    Console.WriteLine($"{test.Name}  ({timer.Elapsed.TotalSeconds:F1}s, {tokens} tokens)");
    foreach (var problem in problems) Console.WriteLine($"      {problem}");
    if (!ok && answer != "") Console.WriteLine($"      answer: {answer}");

    bool Has(string word) => answer.Contains(word, StringComparison.OrdinalIgnoreCase);
}

Console.WriteLine($"\n{passed} of {tests.Count} passed");
return passed == tests.Count ? 0 : 1;

record Test(string Name, List<string> Ask, List<List<string>> Must, List<string> MustNot);
record Reply(string ConversationId, string Answer, int InputTokens, int OutputTokens);