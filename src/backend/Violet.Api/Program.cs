var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
app.Run();

/// <summary>
/// Exposes the minimal API entry point so <c>WebApplicationFactory</c> can host it in tests.
/// </summary>
public partial class Program;
