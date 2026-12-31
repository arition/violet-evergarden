using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Telegram.Bot.Exceptions;
using Violet.Infrastructure.Ingestion;
using Violet.Infrastructure.UrlCapture;

namespace Violet.Api;

/// <summary>Tracks what the bot can safely retry or report for a single authorized update.</summary>
internal sealed class TelegramUpdateAttempt
{
    /// <summary>Only captures carry a durable delivery ID. Never replay a callback or a failed confirmation.</summary>
    internal bool SavingCapture { get; set; }

    /// <summary>Plain text to send if the handler or its rich reply fails.</summary>
    internal string Notice { get; set; } = "I couldn't confirm the result. Check your library before trying again.";

    /// <summary>Report known rejections directly. A lost database response can leave the commit uncertain.</summary>
    internal string NoticeFor(Exception exception) => SavingCapture && exception is
        (CaptureRejectedException or UrlCaptureException or ApiRequestException or RequestException or HttpRequestException or InvalidDataException or IOException)
        ? "Could not save to Vault." : Notice;

    /// <summary>EF can wrap transient database errors in query or update exceptions.</summary>
    internal bool CanRetry(Exception exception)
    {
        if (!SavingCapture)
        {
            return false;
        }
        while (exception is (InvalidOperationException or DbUpdateException) && exception.InnerException is { } inner)
        {
            exception = inner;
        }
        return exception is DbException { IsTransient: true } or HttpRequestException or
            ApiRequestException { ErrorCode: >= 500 } or UrlCaptureException { Failure: UrlCaptureFailure.Unavailable };
    }
}
