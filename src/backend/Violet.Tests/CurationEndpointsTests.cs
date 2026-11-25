using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Violet.Infrastructure.BlobStorage;
using Violet.Infrastructure.Persistence.Entities;
using Xunit;

namespace Violet.Tests;

/// <summary>Exercises item curation through the local HTTP API.</summary>
[Collection("Capture settings")]
public sealed class CurationEndpointsTests
{
    /// <summary>Repeated promotion preserves the item and schedules the outputs selected at promotion.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PromotesOnceAndClientCaptureFulfillsRequestedSnapshots(bool isVisualEnabledAtPromotion)
    {
        await using var test = new CaptureTestHost();
        await test.SetSettingAsync("visual_snapshots_enabled", isVisualEnabledAtPromotion);
        var url = $"{test.BaseUrl}/promote";
        var stream = await test.PostAsync<CapturedItem>("webpage", new { tier = "Stream", url });
        var path = $"/api/items/{stream.Id}";
        Assert.NotNull(stream.ExpiresAt);

        await Task.WhenAll(test.VerifyAsync(HttpMethod.Put, $"{path}/promote", HttpStatusCode.NoContent),
            test.VerifyAsync(HttpMethod.Put, $"{path}/promote", HttpStatusCode.NoContent));
        var promoted = await test.ReadAsync<CuratedItem>(HttpMethod.Get, $"{path}/curation", HttpStatusCode.OK);
        Assert.Equal((stream.Id, "Vault", null), (promoted.Id, promoted.Tier, promoted.ExpiresAt));
        Assert.Empty(test.Files());
        var job = await test.Db.EnrichmentJobs.AsNoTracking().SingleAsync(job => job.ItemId == stream.Id, test.Token);
        Assert.Equal((EnrichmentPass.Deep, EnrichmentJobState.Pending), (job.Pass, job.State));
        var pendingRequest = await test.Db.VaultSnapshotRequests.AsNoTracking().SingleAsync(request => request.ItemId == stream.Id, test.Token);
        Assert.Equal((true, isVisualEnabledAtPromotion), (pendingRequest.RequestHtml, pendingRequest.RequestVisual));

        // Turning off visual snapshots does not discard an already recorded request.
        await test.SetSettingAsync("visual_snapshots_enabled", false);
        const string html = "<!doctype html><html><body>Archived from the client</body></html>";
        Assert.Equal(stream.Id, (await test.PostAsync<CapturedItem>("webpage", new { tier = "Vault", url, htmlSnapshot = html })).Id);
        Assert.Equal(isVisualEnabledAtPromotion, await test.Db.VaultSnapshotRequests.AnyAsync(request => request.ItemId == stream.Id, test.Token));
        if (isVisualEnabledAtPromotion)
        {
            var (screenshot, hash) = await test.MakePngAsync();
            Assert.Equal(stream.Id, (await test.PostAsync<CapturedItem>("webpage", new { tier = "Vault", url, visualSnapshot = screenshot })).Id);
            Assert.Equal(screenshot, await test.ReadBlobAsync(hash));
        }
        Assert.False(await test.Db.VaultSnapshotRequests.AnyAsync(request => request.ItemId == stream.Id, test.Token));
        Assert.Equal(1, await test.Db.EnrichmentJobs.CountAsync(job => job.ItemId == stream.Id, test.Token));
        var savedPage = await test.ItemAsync(stream.Id);
        Assert.Equal(html, Encoding.UTF8.GetString(await test.ReadBlobAsync(Assert.IsType<string>(savedPage.HtmlSnapshotBlob), BlobEncoding.ZstandardHtml)));
    }

    /// <summary>Favorites and multiple collection memberships change without copying or deleting the capture.</summary>
    [Fact]
    public async Task FavoritesAndCollectionsCanBeChangedIndependently()
    {
        await using var test = new CaptureTestHost();
        var (bytes, _) = await test.MakePngAsync();
        var original = await test.PostAsync<CapturedItem>("image", new { tier = "Stream", url = $"{test.BaseUrl}/image", bytes });
        var path = $"/api/items/{original.Id}";
        var originalCuration = await test.ReadAsync<CuratedItem>(HttpMethod.Get, $"{path}/curation", HttpStatusCode.OK);
        await test.VerifyAsync(HttpMethod.Put, $"{path}/favorite", HttpStatusCode.BadRequest, new { });
        await test.VerifyAsync(HttpMethod.Put, $"{path}/favorite", HttpStatusCode.NoContent, new { isFavorite = true });
        var favorite = await test.ReadAsync<CuratedItem>(HttpMethod.Get, $"{path}/curation", HttpStatusCode.OK);
        Assert.True(favorite.IsFavorite);
        Assert.Equal(originalCuration.ExpiresAt, favorite.ExpiresAt);
        await test.VerifyAsync(HttpMethod.Post, "/api/collections", HttpStatusCode.BadRequest, new { name = " \t " });
        var first = await CreateCollectionAsync(test, " Board one ");
        var second = await CreateCollectionAsync(test, "Board two");
        Assert.Equal("Board one", first.Name);
        foreach (var collection in new[] { first, second })
        {
            var route = $"/api/collections/{collection.Id}";
            await test.VerifyAsync(HttpMethod.Put, $"{route}/items/{original.Id}", HttpStatusCode.NoContent);
            await test.VerifyAsync(HttpMethod.Put, $"{route}/items/{original.Id}", HttpStatusCode.NoContent);
            var details = await test.ReadAsync<CollectionMembers>(HttpMethod.Get, route, HttpStatusCode.OK);
            Assert.Equal(original.Id, Assert.Single(details.ItemIds));
        }
        var assigned = await test.ReadAsync<CuratedItem>(HttpMethod.Get, $"{path}/curation", HttpStatusCode.OK);
        Assert.Equal(new[] { first.Id, second.Id }.Order(), assigned.CollectionIds.Order());
        await test.VerifyAsync(HttpMethod.Delete, $"/api/collections/{first.Id}/items/{original.Id}", HttpStatusCode.NoContent);
        var remaining = await test.ReadAsync<CuratedItem>(HttpMethod.Get, $"{path}/curation", HttpStatusCode.OK);
        Assert.Equal(second.Id, Assert.Single(remaining.CollectionIds));
        await test.VerifyAsync(HttpMethod.Put, $"/api/collections/{second.Id}", HttpStatusCode.NoContent, new { name = "Renamed" });
        var collections = await test.ReadAsync<CollectionSummary[]>(HttpMethod.Get, "/api/collections", HttpStatusCode.OK);
        Assert.Contains(new CollectionSummary(second.Id, "Renamed"), collections);
        await test.VerifyAsync(HttpMethod.Delete, $"/api/collections/{second.Id}", HttpStatusCode.NoContent);
        await test.VerifyAsync(HttpMethod.Get, $"/api/collections/{second.Id}", HttpStatusCode.NotFound);
        await test.VerifyAsync(HttpMethod.Put, $"{path}/favorite", HttpStatusCode.NoContent, new { isFavorite = false });
        var updated = await test.ReadAsync<CuratedItem>(HttpMethod.Get, $"{path}/curation", HttpStatusCode.OK);
        Assert.False(updated.IsFavorite);
        Assert.Empty(updated.CollectionIds);
        Assert.Equal(("Stream", originalCuration.ExpiresAt), (updated.Tier, updated.ExpiresAt));
        Assert.Equal(2, test.Files().Length);
    }

    /// <summary>Accept converts AI provenance while removal targets only the requested provenance.</summary>
    [Fact]
    public async Task AcceptsAndRemovesTagsByProvenance()
    {
        await using var test = new CaptureTestHost();
        var item = await test.PostAsync<CapturedItem>("webpage", new { tier = "Stream", url = $"{test.BaseUrl}/tags" });
        var path = $"/api/items/{item.Id}";
        var first = new Tag { Id = Guid.NewGuid(), Name = $"{test.BaseUrl}/first" };
        var second = new Tag { Id = Guid.NewGuid(), Name = $"{test.BaseUrl}/second" };
        test.Db.Tags.AddRange(first, second);
        test.Db.ItemTags.AddRange(new ItemTag { ItemId = item.Id, TagId = first.Id, Source = TagSource.Ai },
            new ItemTag { ItemId = item.Id, TagId = second.Id, Source = TagSource.Ai });
        await test.Db.SaveChangesAsync(test.Token);

        await test.VerifyAsync(HttpMethod.Post, $"{path}/tags/manual", HttpStatusCode.NoContent, new { name = first.Name });
        var initial = await test.ReadAsync<CuratedItem>(HttpMethod.Get, $"{path}/curation", HttpStatusCode.OK);
        Assert.Equal(new[] { "ai", "manual" }, initial.Tags.Where(tag => tag.Id == first.Id).Select(tag => tag.Source).Order());
        await test.VerifyAsync(HttpMethod.Delete, $"{path}/tags/manual/{first.Id}", HttpStatusCode.NoContent);
        await test.VerifyAsync(HttpMethod.Put, $"{path}/tags/ai/{first.Id}/accept", HttpStatusCode.NoContent);
        await test.VerifyAsync(HttpMethod.Put, $"{path}/tags/ai/{first.Id}/accept", HttpStatusCode.NoContent);
        await test.VerifyAsync(HttpMethod.Put, $"{path}/tags/ai/{Guid.NewGuid()}/accept", HttpStatusCode.NotFound);
        await test.VerifyAsync(HttpMethod.Post, $"{path}/tags/manual", HttpStatusCode.NoContent, new { name = second.Name });
        await test.VerifyAsync(HttpMethod.Delete, $"{path}/tags/ai/{second.Id}", HttpStatusCode.NoContent);
        var updated = await test.ReadAsync<CuratedItem>(HttpMethod.Get, $"{path}/curation", HttpStatusCode.OK);
        Assert.Equal(new[] { new TagAssignment(first.Id, first.Name, "manual"), new TagAssignment(second.Id, second.Name, "manual") }, updated.Tags);
    }

    /// <summary>Creates a collection over HTTP and registers it for cleanup.</summary>
    private static async Task<CollectionSummary> CreateCollectionAsync(CaptureTestHost test, string name)
    {
        var collection = await test.ReadAsync<CollectionSummary>(HttpMethod.Post, "/api/collections", HttpStatusCode.Created, new { name });
        test.TrackCollection(collection.Id);
        return collection;
    }

    /// <summary>Retention fields returned by capture.</summary>
    private sealed record CapturedItem(Guid Id, DateTimeOffset? ExpiresAt);

    /// <summary>The item curation view returned over HTTP.</summary>
    private sealed record CuratedItem(Guid Id, string Tier, DateTimeOffset? ExpiresAt, bool IsFavorite, TagAssignment[] Tags, Guid[] CollectionIds);

    /// <summary>A tag and the source of its assignment.</summary>
    private sealed record TagAssignment(Guid Id, string Name, string Source);

    /// <summary>The owner-facing collection identity and label.</summary>
    private sealed record CollectionSummary(Guid Id, string Name);

    /// <summary>The member identities returned by the collection detail endpoint.</summary>
    private sealed record CollectionMembers(Guid[] ItemIds);
}
