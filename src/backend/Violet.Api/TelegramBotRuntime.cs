namespace Violet.Api;

/// <summary>Coordinates polling reloads after settings commits and tracks live bot status for Settings reads.</summary>
internal sealed class TelegramBotRuntime : IDisposable
{
    private readonly Lock gate = new();
    private CancellationTokenSource reloadSignal = new();
    private volatile PollingState? currentState;

    /// <summary>Pairs reported status and bot username with a settings revision so readers never mix sessions.</summary>
    private sealed record PollingState(long Revision, TelegramBotStatus Status, string? BotUsername);

    /// <summary>Last polling status reported by the worker.</summary>
    internal TelegramBotStatus Status => currentState?.Status ?? TelegramBotStatus.Off;

    /// <summary>Links a session token before reading the database so a concurrent commit also cancels startup.</summary>
    internal CancellationTokenSource CreateSession(CancellationToken stoppingToken)
    {
        lock (gate)
        {
            return CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, reloadSignal.Token);
        }
    }

    /// <summary>Cancels the active poll or idle wait. Runs cancellation callbacks outside the lock.</summary>
    internal void NotifyChanged()
    {
        CancellationTokenSource previous;
        lock (gate)
        {
            previous = reloadSignal;
            reloadSignal = new();
        }
        using (previous)
        {
            previous.Cancel();
        }
    }

    /// <summary>Publishes the status and resolved username for a settings revision without retaining credentials.</summary>
    internal void Report(long revision, TelegramBotStatus status, string? botUsername = null) =>
        currentState = new PollingState(revision, status, botUsername);

    /// <summary>Overlays the worker's live status when it matches the snapshot revision and the snapshot is not blocked.</summary>
    internal TelegramBotSettingsView ResolveView(TelegramBotSettingsSnapshot snapshot)
    {
        var view = snapshot.View;
        if (currentState is not { } state || state.Revision != snapshot.Revision || view.Status == TelegramBotStatus.Blocked)
        {
            return view;
        }
        return view with { Status = state.Status, BotUsername = state.BotUsername ?? view.BotUsername };
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (gate)
        {
            reloadSignal.Dispose();
        }
    }
}
