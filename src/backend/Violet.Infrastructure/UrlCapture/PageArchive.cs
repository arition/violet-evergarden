using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using SmartReader;

namespace Violet.Infrastructure.UrlCapture;

/// <summary>Builds an offline HTML archive and reader text from bounded HTML, without loading anything through the DOM parser.</summary>
internal static partial class PageArchive
{
    private const int MaxNodes = 8_000;
    private const int MaxDepth = 64;
    private const string OfflinePolicy = "default-src 'none'; img-src data:; font-src data:; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'";

    /// <summary>Accepts static and rendered DOMs through the same archive pipeline.</summary>
    internal static async Task<ArchivedPage> CreateAsync(FetchedResource page, PublicHttpFetcher fetcher, CancellationToken cancellationToken)
    {
        if (page.ContentType?.MediaType is not { } contentType ||
            !contentType.Equals("text/html", StringComparison.OrdinalIgnoreCase) &&
            !contentType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase))
        {
            throw new UrlCaptureException(UrlCaptureFailure.Upstream, "The URL did not return an HTML document.");
        }

        using var input = new MemoryStream(page.Bytes, writable: false);
        var document = await new HtmlParser().ParseDocumentAsync(input, HtmlStreamSourceMode.Buffered,
            ReadEncoding(page.ContentType.CharSet), cancellationToken);
        CheckShape(document, cancellationToken);
        foreach (var element in document.QuerySelectorAll("script, template, noscript, iframe, frame, frameset, object, embed, applet, portal, base, meta, svg, math, audio, video, source, track"))
        {
            element.Remove();
        }

        var bodyText = document.Body?.TextContent;
        var reader = new Reader(page.Url.AbsoluteUri, (IHtmlDocument)document.Clone(true)) { MaxElemsToParse = MaxNodes };
        var article = await reader.GetArticleAsync(cancellationToken);
        var title = CleanText(string.IsNullOrWhiteSpace(article.Title) ? document.Title : article.Title, 4096);
        var text = CleanText(string.IsNullOrWhiteSpace(article.TextContent) ? bodyText : article.TextContent, 1_048_576);

        var assets = new ArchiveAssets(fetcher);
        foreach (var element in document.QuerySelectorAll("*"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (element.LocalName == "link")
            {
                await InlineStylesheetAsync(document, element, page.Url, assets, cancellationToken);
                continue;
            }
            var imageSource = element.LocalName == "img" ? element.GetAttribute("src") : null;
            foreach (var attribute in element.Attributes.ToArray())
            {
                if (attribute.Name.StartsWith("on", StringComparison.OrdinalIgnoreCase) ||
                    attribute.LocalName is "src" or "srcset" or "imagesrcset" or "href" or "poster" or "background" or
                        "ping" or "action" or "formaction" or "srcdoc" or "data" or "codebase" or "archive" or "manifest")
                {
                    element.RemoveAttribute(attribute.Name);
                }
            }
            if (imageSource is not null && await assets.EmbedAsync(page.Url, imageSource, cancellationToken) is { } image)
            {
                element.SetAttribute("src", image);
            }
            if (element.LocalName == "style")
            {
                element.TextContent = await RewriteCssAsync(element.TextContent, page.Url, assets, cancellationToken);
            }
            if (element.GetAttribute("style") is { } style)
            {
                element.SetAttribute("style", await RewriteCssAsync(style, page.Url, assets, cancellationToken));
            }
        }
        if (document.Head is { } head)
        {
            var policy = document.CreateElement("meta");
            policy.SetAttribute("http-equiv", "Content-Security-Policy");
            policy.SetAttribute("content", OfflinePolicy);
            var charset = document.CreateElement("meta");
            charset.SetAttribute("charset", "utf-8");
            head.Prepend(charset, policy);
        }
        return new ArchivedPage(title, text, "<!doctype html>\n" + document.DocumentElement!.ToHtml());
    }

    /// <summary>Checks depth before any recursive traversal and caps Readability's input size.</summary>
    private static void CheckShape(IDocument document, CancellationToken cancellationToken)
    {
        var count = 0;
        var pending = new Stack<(INode Node, int Depth)>();
        pending.Push((document, 0));
        while (pending.TryPop(out var entry))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++count > MaxNodes || entry.Depth > MaxDepth)
            {
                throw new UrlCaptureException(UrlCaptureFailure.Upstream, "The HTML document exceeded the capture complexity limit.");
            }
            foreach (var child in entry.Node.ChildNodes)
            {
                pending.Push((child, entry.Depth + 1));
            }
        }
    }

    /// <summary>Uses the declared encoding when supported; otherwise the HTML parser sniffs the original bytes.</summary>
    private static Encoding? ReadEncoding(string? charset)
    {
        try
        {
            return charset is null ? null : Encoding.GetEncoding(charset.Trim('"'));
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Stores extracted reader content as plain text, not as active markup.</summary>
    private static string? CleanText(string? value, int limit)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        var text = value.Replace("\0", "", StringComparison.Ordinal).Trim();
        if (text.Length <= limit)
        {
            return text;
        }
        return text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)];
    }

    /// <summary>Replaces a permitted stylesheet with inline CSS, using the stylesheet's own effective URL for its assets.</summary>
    private static async Task InlineStylesheetAsync(IDocument document, IElement link, Uri pageUrl, ArchiveAssets assets,
        CancellationToken cancellationToken)
    {
        if (link.GetAttribute("rel")?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Contains("stylesheet", StringComparer.OrdinalIgnoreCase) == true && link.GetAttribute("href") is { } href &&
            await assets.GetAsync(pageUrl, href, cancellationToken) is { } css &&
            css.ContentType?.MediaType?.Equals("text/css", StringComparison.OrdinalIgnoreCase) == true &&
            assets.TryReserve(css.Bytes.Length))
        {
            var style = document.CreateElement("style");
            if (link.GetAttribute("media") is { } media)
            {
                style.SetAttribute("media", media);
            }
            style.TextContent = await RewriteCssAsync(Encoding.UTF8.GetString(css.Bytes), css.Url, assets, cancellationToken);
            link.Replace(style);
        }
        else
        {
            link.Remove();
        }
    }

    /// <summary>Inlines ordinary CSS url() references; imports, unsupported encodings, and unavailable assets are omitted.</summary>
    private static async Task<string> RewriteCssAsync(string css, Uri baseUrl, ArchiveAssets assets, CancellationToken cancellationToken)
    {
        var output = new StringBuilder(css.Length);
        var start = 0;
        foreach (Match token in CssTokens().Matches(css))
        {
            cancellationToken.ThrowIfCancellationRequested();
            output.Append(css, start, token.Index - start);
            start = token.Index + token.Length;
            if (token.Groups["url"].Success)
            {
                var source = token.Groups["url"].Value.Trim().Trim('"', '\'');
                var data = !source.Contains('\\') ? await assets.EmbedAsync(baseUrl, source, cancellationToken) : null;
                output.Append("url(\"").Append(data ?? "data:,").Append("\")");
            }
            else if (!token.Groups["discard"].Success)
            {
                output.Append(token.Value);
            }
        }
        output.Append(css, start, css.Length - start);
        // HTML serializes style text raw. Do not let CSS terminate the style element.
        return output.ToString().Replace("<", "", StringComparison.Ordinal).Replace("\0", "", StringComparison.Ordinal);
    }

    /// <summary>Skips quoted strings and comments while looking for supported CSS resource tokens.</summary>
    [GeneratedRegex("(?<discard>/\\*.*?\\*/|@import[^;{}]*(?:;|$))|\"(?:\\\\.|[^\"\\\\])*\"|'(?:\\\\.|[^'\\\\])*'|\\burl\\(\\s*(?<url>\"(?:\\\\.|[^\"\\\\])*\"|'(?:\\\\.|[^'\\\\])*'|[^)]*)\\)",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CssTokens();
}

/// <summary>Reader metadata and a self-contained UTF-8 document ready for archived storage.</summary>
internal sealed record ArchivedPage(string? Title, string? ReadableText, string Html);

/// <summary>Shares one resource and inlining budget across a page and all its stylesheets.</summary>
internal sealed class ArchiveAssets(PublicHttpFetcher fetcher)
{
    private const int MaxResources = 24;
    private const int MaxResourceBytes = 512 * 1024;
    private const int MaxInlineChars = 4 * 1024 * 1024;
    private static readonly TimeSpan DownloadWindow = TimeSpan.FromSeconds(4);
    private readonly Dictionary<Uri, FetchedResource?> resources = [];
    private readonly long downloadStartedAt = Stopwatch.GetTimestamp();
    private int inlineChars;
    private int downloadedBytes;

    /// <summary>Allows only media types usable inside passive image and font elements.</summary>
    private static bool CanEmbed(string? mediaType) => mediaType?.ToLowerInvariant() is "image/png" or "image/jpeg" or
        "image/gif" or "image/webp" or "image/avif" or "image/x-icon" or "font/woff" or "font/woff2" or
        "font/ttf" or "font/otf" or "application/font-woff";

    /// <summary>Charges every output occurrence even when its resource was already downloaded.</summary>
    internal bool TryReserve(int chars)
    {
        if (chars > MaxInlineChars - inlineChars)
        {
            return false;
        }
        inlineChars += chars;
        return true;
    }

    /// <summary>Fetches a resource at most once and omits policy-blocked or unavailable dependencies.</summary>
    internal async Task<FetchedResource?> GetAsync(Uri baseUrl, string source, CancellationToken cancellationToken)
    {
        if (source.Length is 0 or > 4096 || source.StartsWith('#') || source.Contains('\\') ||
            !Uri.TryCreate(baseUrl, source, out var url) || url.Scheme is not ("http" or "https"))
        {
            return null;
        }
        try
        {
            url = PublicHttpFetcher.RequirePublicUrl(url.AbsoluteUri);
            if (resources.TryGetValue(url, out var known))
            {
                return known;
            }
            var remaining = DownloadWindow - Stopwatch.GetElapsedTime(downloadStartedAt);
            if (resources.Count >= MaxResources || downloadedBytes >= MaxInlineChars || remaining <= TimeSpan.Zero)
            {
                return null;
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(remaining);
            resources[url] = null;
            var resource = await fetcher.GetAsync(url, Math.Min(MaxResourceBytes, MaxInlineChars - downloadedBytes), deadline.Token);
            downloadedBytes += resource.Bytes.Length;
            return resources[url] = resource;
        }
        catch (Exception exception) when (exception is UrlCaptureException ||
            exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Produces a data URI for an allowable image or font, or drops the reference.</summary>
    internal async Task<string?> EmbedAsync(Uri baseUrl, string source, CancellationToken cancellationToken)
    {
        if (source.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = source.IndexOf(',');
            if (comma is > 12 and < 48 && source.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase) &&
                CanEmbed(source[5..(comma - 7)]) && source.Length <= MaxResourceBytes &&
                !source.AsSpan(comma + 1).ContainsAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/=".AsSpan()) &&
                TryReserve(source.Length))
            {
                return source;
            }
            return null;
        }
        var resource = await GetAsync(baseUrl, source, cancellationToken);
        var type = resource?.ContentType?.MediaType;
        return CanEmbed(type) && TryReserve(32 + 4 * ((resource!.Bytes.Length + 2) / 3))
            ? $"data:{type!.ToLowerInvariant()};base64,{Convert.ToBase64String(resource.Bytes)}" : null;
    }
}
