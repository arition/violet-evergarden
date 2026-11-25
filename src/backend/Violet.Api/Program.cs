using Microsoft.EntityFrameworkCore;
using Violet.Infrastructure.Persistence;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddDbContext<VioletDbContext>(options => options.UseNpgsql(
    builder.Configuration.GetConnectionString("Violet"), postgres => postgres.UseVector()));

var app = builder.Build();
app.Run();

/// <summary>
/// Exposes the minimal API entry point so <c>WebApplicationFactory</c> can host it in tests.
/// </summary>
public partial class Program;
