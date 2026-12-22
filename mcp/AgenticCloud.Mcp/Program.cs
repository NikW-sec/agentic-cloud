var builder = WebApplication.CreateBuilder(args);
builder.Services.AddMcpServer().WithHttpTransport().WithTools<Health>().WithTools<AllFiles>().WithTools<Upload>();   //add mcp server to the websites services and configure as streamable http (mcp run locally and agents request through http)

var app = builder.Build();

app.MapGet("/", () => "");
app.MapGet("/status", () => "Agentic Cloud mcp is on");
app.MapMcp("/mcp"); //for mcp communication

app.Run();

