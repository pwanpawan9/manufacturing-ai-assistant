#:package ModelContextProtocol@2.5.0
#:property PublishAot=false

// Day 14: a small MCP client. It connects to our server, lists the tools and calls each one.
// Start the app first, then run:  dotnet run --file evals/mcp.cs
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

Console.OutputEncoding = System.Text.Encoding.UTF8;
var url = args.Length > 0 ? args[0] : "http://localhost:5266/mcp";

await using var client = await McpClient.CreateAsync(
    new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(url) }));

Console.WriteLine("Tools:");
foreach (var tool in await client.ListToolsAsync())
    Console.WriteLine($"  {tool.Name}: {tool.Description}");

await CallAsync("search_manual", new() { ["question"] = "How often should I clean the fan blades?" });
await CallAsync("get_ticket_status", new() { ["ticketNumber"] = 1001 });
await CallAsync("count_tickets", new() { ["days"] = 30 });

async Task CallAsync(string name, Dictionary<string, object?> input)
{
    var result = await client.CallToolAsync(name, input);
    var text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));
    Console.WriteLine($"\n== {name}{(result.IsError == true ? " (error)" : "")}\n{(text.Length > 400 ? text[..400] + "..." : text)}");
}