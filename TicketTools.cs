using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using System.Threading.RateLimiting;

record TicketDraft(string Product, string Issue, bool SafetyRisk, string Priority);

// State of one chat message while tools run.
class TicketSession(string chatId, TicketDraft? shownDraft)
{
    public string ChatId => chatId;
    public TicketDraft? ShownDraft { get; set; } = shownDraft; // the user saw this in an EARLIER message
    public int? SavedNumber { get; set; }
}

// Day 13: actions the model may ask for. The model only asks, this C# code decides and does the work.
class TicketTools(Database database, IMemoryCache cache, ILogger<TicketTools> logger)
{
    public const string Instructions =
     "COMPLAINTS: You can register complaints and look them up with tools. " +
     "To register one, you need the product type and the problem. " +
     "The type is enough, for example mixer or fan. Never ask for the exact model name. " +
     "When the user has given both, call prepare_ticket at once, without asking anything first. " +
     "Ask a question only if the product type or the problem is really missing. " +
     "After prepare_ticket, show the product and the problem, and ask the user to confirm. " +
     "Call save_ticket only after the user says yes in a new message. " +
     "Never say a complaint is registered unless save_ticket returned a ticket number. " +
     "For a status, ask for the ticket number and call get_ticket_status. " +
     "The rule about missing manual pages does not stop you from registering a complaint. " +
     "For burning smell, smoke, sparks or electric shock, first tell the user to switch off the main power.";

    // What the model sees: name, purpose and allowed inputs of each tool.
    public static readonly JsonElement Definitions = JsonDocument.Parse("""
    [
      { "type": "function", "function": {
          "name": "prepare_ticket",
          "description": "Prepare a complaint so the user can check it. This does not save it.",
          "strict": true,
          "parameters": { "type": "object", "properties": {
              "product":    { "type": "string", "enum": ["Fan", "Mixer", "Iron", "Water Heater", "Sewing Machine", "Other"] },
              "issue":      { "type": "string", "description": "The problem in short, simple English" },
              "safetyRisk": { "type": "boolean", "description": "True for fire, smoke, burning smell, sparks, shock or injury" }
            }, "required": ["product", "issue", "safetyRisk"], "additionalProperties": false } } },
      { "type": "function", "function": {
          "name": "save_ticket",
          "description": "Save the prepared complaint. Use only after the user confirmed it in a new message.",
          "strict": true,
          "parameters": { "type": "object", "properties": {}, "required": [], "additionalProperties": false } } },
      { "type": "function", "function": {
          "name": "get_ticket_status",
          "description": "Get the status of one complaint by its ticket number.",
          "strict": true,
          "parameters": { "type": "object", "properties": {
              "ticketNumber": { "type": "integer" }
            }, "required": ["ticketNumber"], "additionalProperties": false } } },
      { "type": "function", "function": {
          "name": "count_tickets",
          "description": "Count complaints of the last days, per product.",
          "strict": true,
          "parameters": { "type": "object", "properties": {
              "days": { "type": "integer", "description": "How many days back, 1 to 365" }
            }, "required": ["days"], "additionalProperties": false } } }
    ]
    """).RootElement;

    public TicketSession StartSession(string chatId) => new(chatId, cache.Get<TicketDraft>(Key(chatId)));

    // Runs one tool and returns JSON for the model. Errors go back as data, so the model can explain them.
    public async Task<string> RunAsync(string name, string arguments, TicketSession session, CancellationToken ct)
    {
        logger.LogInformation("Tool {Name} {Arguments}", name, arguments);
        try
        {
            using var json = JsonDocument.Parse(string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments);
            var input = json.RootElement;
            object result = name switch
            {
                "prepare_ticket" => Prepare(input, session),
                "save_ticket" => await SaveAsync(session, ct),
                "get_ticket_status" => await GetStatusAsync(input.GetProperty("ticketNumber").GetInt32(), ct),
                "count_tickets" => await CountAsync(Math.Clamp(input.GetProperty("days").GetInt32(), 1, 365), ct),
                _ => new { error = "Unknown tool" }
            };
            return JsonSerializer.Serialize(result);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Tool {Name} failed", name);
            return """{"error":"The tool failed. Nothing was saved. Tell the user to try again later."}""";
        }
    }

    object Prepare(JsonElement input, TicketSession session)
    {
        var product = input.GetProperty("product").GetString()?.Trim() ?? "";
        var issue = input.GetProperty("issue").GetString()?.Trim() ?? "";
        var risk = input.GetProperty("safetyRisk").GetBoolean();
        if (product == "" || issue.Length is 0 or > 500)
            return new { error = "Product and a problem of up to 500 characters are needed." };

        var draft = new TicketDraft(product, issue, risk, risk ? "High" : "Medium"); // priority is our rule, not the model's
        cache.Set(Key(session.ChatId), draft, TimeSpan.FromMinutes(30));
        session.ShownDraft = null; // new details must be shown before they can be saved
        return new { status = "NOT saved yet. Show this to the user and ask for confirmation.", draft.Product, draft.Issue, draft.Priority };
    }

    async Task<object> SaveAsync(TicketSession session, CancellationToken ct)
    {
        // The real protection: without a draft from an earlier message nothing is saved, whatever the model says.
        if (session.ShownDraft is not { } draft)
            return new { error = "Not saved. Show the prepared complaint and wait for the user's yes." };

        await using var connection = await database.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO dbo.Ticket (Product, Issue, Priority, SafetyRisk)
            OUTPUT inserted.TicketId
            VALUES (@product, @issue, @priority, @risk);
            """;
        command.Parameters.AddWithValue("@product", draft.Product);
        command.Parameters.AddWithValue("@issue", draft.Issue);
        command.Parameters.AddWithValue("@priority", draft.Priority);
        command.Parameters.AddWithValue("@risk", draft.SafetyRisk);
        var number = Convert.ToInt32(await command.ExecuteScalarAsync(ct));

        session.ShownDraft = null; // one confirmation saves one ticket
        session.SavedNumber = number;
        cache.Remove(Key(session.ChatId));
        return new { ticketNumber = number, status = "Open", draft.Priority };
    }

    async Task<object> GetStatusAsync(int number, CancellationToken ct)
    {
        await using var connection = await database.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Product, Issue, Priority, Status, CreatedAt FROM dbo.Ticket WHERE TicketId = @id;";
        command.Parameters.AddWithValue("@id", number);

        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return new { error = $"No complaint with number {number}." };
        return new
        {
            ticketNumber = number,
            product = reader.GetString(0),
            issue = reader.GetString(1),
            priority = reader.GetString(2),
            status = reader.GetString(3),
            createdOn = reader.GetDateTime(4).AddHours(5.5).ToString("dd MMM yyyy") // UTC to India time
        };
    }

    async Task<object> CountAsync(int days, CancellationToken ct)
    {
        await using var connection = await database.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Product, COUNT(*) AS Total, SUM(CASE WHEN Status = 'Open' THEN 1 ELSE 0 END) AS OpenCount
            FROM dbo.Ticket
            WHERE CreatedAt >= DATEADD(DAY, -@days, SYSUTCDATETIME())
            GROUP BY Product
            ORDER BY Total DESC;
            """;
        command.Parameters.AddWithValue("@days", days);

        var products = new List<object>();
        int total = 0, open = 0;
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            total += reader.GetInt32(1);
            open += reader.GetInt32(2);
            products.Add(new { product = reader.GetString(0), count = reader.GetInt32(1) });
        }
        return new { days, total, open, products }; // totals are added in C#, not by the model
    }

    static string Key(string chatId) => $"ticket-draft:{chatId}";
}