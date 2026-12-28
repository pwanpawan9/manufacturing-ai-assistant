using System.ComponentModel;
using ModelContextProtocol.Server;

// Day 14: the same abilities, offered to other AI apps (VS Code, Claude and so on) over MCP.
// Three tools only read. create_ticket writes, so the AI app has to ask its user first.
[McpServerToolType]
class McpTools(ManualSearch manuals, TicketTools tickets)
{
    [McpServerTool(Name = "search_manual", ReadOnly = true)]
    [Description("Search the product manuals. Returns matching pages with file name and page number.")]
    public async Task<string> SearchManual(
        [Description("A short question in English, for example: how often to clean fan blades")] string question,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(question) || question.Length > 500)
            return "Give a question of 1 to 500 characters.";
        try
        {
            var pages = await manuals.SearchAsync(question, null, ct);
            return pages.Count == 0
                ? "No matching page found. Do not guess an answer."
                : string.Join("\n\n", pages.Select(p => $"[{p.File}, page {p.Page}]\n{p.Text}"));
        }
        catch (ManualSearchException) // the details are in our log, not for the outside
        {
            return "Manual search is not working right now. Do not guess an answer.";
        }
    }

    [McpServerTool(Name = "get_ticket_status", ReadOnly = true)]
    [Description("Get the status of one complaint by its ticket number.")]
    public Task<string> GetTicketStatus([Description("Ticket number, for example 1001")] int ticketNumber, CancellationToken ct) =>
        RunAsync("get_ticket_status", $$"""{"ticketNumber":{{ticketNumber}}}""", ct);

    [McpServerTool(Name = "count_tickets", ReadOnly = true)]
    [Description("Count complaints of the last days, per product.")]
    public Task<string> CountTickets([Description("How many days back, 1 to 365")] int days, CancellationToken ct) =>
        RunAsync("count_tickets", $$"""{"days":{{days}}}""", ct);

    // Not read-only: the AI app must ask its user before it runs this (VS Code shows an Allow button).
    [McpServerTool(Name = "create_ticket", ReadOnly = false, Destructive = false, Idempotent = false)]
    [Description("Save a new complaint. First show the details to the user and get a clear yes. Returns the ticket number.")]
    public async Task<string> CreateTicket(
        [Description("One of: Fan, Mixer, Iron, Water Heater, Sewing Machine, Other")] string product,
        [Description("The problem in short, simple English")] string issue,
        [Description("True for fire, smoke, burning smell, sparks, shock or injury")] bool safetyRisk,
        CancellationToken ct)
    {
        string[] allowed = ["Fan", "Mixer", "Iron", "Water Heater", "Sewing Machine", "Other"];
        var match = allowed.FirstOrDefault(p => p.Equals(product?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match is null) return "Not saved. Product must be one of: " + string.Join(", ", allowed);

        issue = issue?.Trim() ?? "";
        if (issue.Length is 0 or > 500) return "Not saved. Describe the problem in 1 to 500 characters.";

        // Priority is our rule, not the AI's choice.
        var draft = new TicketDraft(match, issue, safetyRisk, safetyRisk ? "High" : "Medium");
        return await tickets.RunAsync("save_ticket", "{}", new TicketSession("mcp", draft), ct);
    }

    Task<string> RunAsync(string name, string arguments, CancellationToken ct) =>
        tickets.RunAsync(name, arguments, new TicketSession("mcp", null), ct);
}