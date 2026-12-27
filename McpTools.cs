using System.ComponentModel;
using ModelContextProtocol.Server;

// Day 14: the same abilities, offered to other AI apps (VS Code, Claude and so on) over MCP.
// Read-only on purpose: creating a ticket needs the confirmation step that lives in our own chat.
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

    Task<string> RunAsync(string name, string arguments, CancellationToken ct) =>
        tickets.RunAsync(name, arguments, new TicketSession("mcp", null), ct);
}