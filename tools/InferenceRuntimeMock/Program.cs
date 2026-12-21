using System.Text.Json;

// Test only: mimics the local llama.cpp HTTP interface, not model inference.
string Argument(string name) => args[Array.IndexOf(args, name) + 1];
var model = Argument("--alias");
var key = File.ReadAllText(Argument("--api-key-file")).Trim();
var builder = WebApplication.CreateBuilder(Array.Empty<string>());
builder.Logging.ClearProviders();
builder.WebHost.UseUrls($"http://127.0.0.1:{Argument("--port")}");
var app = builder.Build();
app.Use(async (context, next) =>
{
    if (context.Request.Headers.Authorization != "Bearer " + key) { context.Response.StatusCode = 401; return; }
    await next();
});
app.MapGet("/health", () => Results.Json(new { status = "ok" }));
app.MapGet("/v1/models", () => Results.Json(new { data = new[] { new { id = model } } }));
app.MapPost("/v1/chat/completions", async (HttpContext ctx) =>
{
    using var body = await JsonDocument.ParseAsync(ctx.Request.Body);
    var root = body.RootElement;
    if (root.GetProperty("model").GetString() != model || root.TryGetProperty("tools", out _))
    { ctx.Response.StatusCode = 400; return; }
    string prompt = root.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString()!;
    ctx.Response.ContentType = "text/event-stream";
    if (prompt == "fail") { await ctx.Response.WriteAsync("data: {\"error\":{\"message\":\"test failure\"}}\n\n"); return; }
    await ctx.Response.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"mock-ok\"},\"finish_reason\":null}]}\n\n");
    await ctx.Response.WriteAsync("data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
});
app.Run();
