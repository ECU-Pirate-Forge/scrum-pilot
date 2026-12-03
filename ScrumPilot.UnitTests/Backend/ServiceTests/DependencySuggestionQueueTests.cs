using Microsoft.Extensions.Logging.Abstractions;
using ScrumPilot.API.Services;
using Xunit;

namespace ScrumPilot.UnitTests.Backend.ServiceTests;

public sealed class DependencySuggestionQueueTests
{
    [Fact]
    public async Task DuplicateWakeupsAreCoalescedUntilProcessingEnds()
    {
        var queue = new DependencySuggestionQueue(NullLogger<DependencySuggestionQueue>.Instance);
        var ticket = new DependencySuggestionTicket(1, 2, 3, "member", Guid.NewGuid(), new string('a', 32), Guid.NewGuid());
        queue.Wake(ticket);
        queue.Wake(ticket);
        using var cancellation = new CancellationTokenSource();
        await using var reader = queue.ReadAllAsync(cancellation.Token).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(ticket, reader.Current);
        Assert.True(queue.Begin(ticket));
        queue.Wake(ticket);
        var next = reader.MoveNextAsync().AsTask();
        Assert.False(next.IsCompleted);
        queue.End(ticket);
        queue.Wake(ticket);
        Assert.True(await next.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(ticket, reader.Current);
    }

    [Fact]
    public async Task EqualLocalIdsInDifferentOrganizationsAreNotCoalesced()
    {
        var queue = new DependencySuggestionQueue(NullLogger<DependencySuggestionQueue>.Instance);
        var first = new DependencySuggestionTicket(1, 2, 3, "member", Guid.NewGuid(), new string('a', 32), Guid.NewGuid());
        var second = first with { OrganizationId = 2 };
        queue.Wake(first);
        queue.Wake(second);
        await using var reader = queue.ReadAllAsync(CancellationToken.None).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(first, reader.Current);
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(second, reader.Current);
    }
}
