using Microsoft.EntityFrameworkCore;
using Npgsql;
using Violet.Infrastructure.Authentication;

namespace Violet.Api;

/// <summary>Processes an opt-in environment seed before the API starts accepting requests.</summary>
internal sealed class OwnerBootstrapSeeder(IConfiguration configuration, IServiceScopeFactory scopes, OwnerBootstrapAccess access) : IHostedService
{
    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var password = configuration["OwnerBootstrap:Password"];
        if (password is null)
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString("Violet")))
        {
            throw new InvalidOperationException("Configure ConnectionStrings:Violet before seeding the owner.");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await using var scope = scopes.CreateAsyncScope();
        var bootstrap = scope.ServiceProvider.GetRequiredService<OwnerBootstrapService>();
        try
        {
            if (!await bootstrap.IsCompleteAsync(deadline.Token))
            {
                if (!OwnerBootstrapService.IsValidPassword(password))
                {
                    throw new InvalidOperationException("OwnerBootstrap:Password does not meet the owner setup password requirements.");
                }
                await bootstrap.TryInitializeAsync(password, sessionTokenHash: null, deadline.Token);
            }
            access.MarkComplete();
        }
        catch (Exception exception) when (exception is NpgsqlException or DbUpdateException ||
            exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("Owner setup could not reach or write to the configured migrated database.");
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
