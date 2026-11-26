using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Violet.Infrastructure.Ingestion;

namespace Violet.Api;

/// <summary>Maps the owner's capture settings inside the workspace route group.</summary>
internal static class OwnerSettingsEndpoints
{
    private const int MaxBodyBytes = 8 * 1024;

    /// <summary>Relies on the workspace filter for HTTPS, the exact Origin on writes, the live session and the deadline.</summary>
    internal static void MapOwnerSettings(this RouteGroupBuilder routes)
    {
        var settings = routes.MapGroup("/settings").WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes));
        settings.MapGet("", async (HttpContext context, CaptureSettingsStore store) => Results.Ok(await store.ReadAsync(context.RequestAborted)));
        settings.MapPut("", SaveAsync);
    }

    /// <summary>Replaces both settings and returns the stored values.</summary>
    private static async Task<IResult> SaveAsync(HttpContext context, CaptureSettingsStore store)
    {
        CaptureSettingsRequest request;
        try
        {
            request = await OwnerAuthEndpoints.ReadJsonAsync<CaptureSettingsRequest>(context, MaxBodyBytes);
        }
        catch (BadHttpRequestException exception)
        {
            return Results.StatusCode(exception.StatusCode);
        }
        catch (JsonException)
        {
            return Results.BadRequest();
        }
        if (request.StreamTtlDays is not { } days || days is < CaptureSettings.MinStreamTtlDays or > CaptureSettings.MaxStreamTtlDays ||
            request.VisualSnapshotsEnabled is not { } isVisualEnabled)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest,
                detail: $"Send streamTtlDays from {CaptureSettings.MinStreamTtlDays} to {CaptureSettings.MaxStreamTtlDays:N0} and visualSnapshotsEnabled as true or false.");
        }
        var settings = new CaptureSettings(days, isVisualEnabled);
        await store.SaveAsync(settings, context.RequestAborted);
        return Results.Ok(settings);
    }

    /// <summary>Both capture settings; neither may be omitted.</summary>
    private sealed record CaptureSettingsRequest(int? StreamTtlDays, bool? VisualSnapshotsEnabled);
}
