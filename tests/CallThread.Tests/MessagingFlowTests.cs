using CallThread.Tests.Infrastructure;

namespace CallThread.Tests;

/// <summary>
/// MediatR patterns from real solutions: generic wrapper commands (IdentifiedCommand&lt;T, R&gt;),
/// domain events published through a base type, and callers that continue through Send/Publish.
/// </summary>
public sealed class MessagingFlowTests(SampleShopFixture fixture)
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task TraceFlow_GenericWrapperResolvesClosedHandlerAndInnerCommand()
        => Snapshot.Match(await fixture.Queries.TraceFlowAsync("PUT /api/returns/{id}/approve", depth: 6, ct: _ct));

    [Fact]
    public async Task TraceFlow_DomainEventPublishedAsINotification()
        => Snapshot.Match(await fixture.Queries.TraceFlowAsync("ApproveReturnCommandHandler.Handle", depth: 4, ct: _ct));

    [Fact]
    public async Task TraceFlow_WrapperMessageAsStart()
        => Snapshot.Match(await fixture.Queries.TraceFlowAsync("IdentifiedCommand", depth: 2, ct: _ct));

    [Fact]
    public async Task TraceFlow_VirtualCallOnThis_UsesTheHandlersOverride()
    {
        // Handle is inherited from IdentifiedCommandHandler<T, R>; CreateResultForDuplicateRequest() is virtual
        // and called on `this`, so for the approve handler it runs that class's override.
        var text = await fixture.Queries.TraceFlowAsync("PUT /api/returns/{id}/approve", depth: 6, ct: _ct);
        Assert.Contains("IdentifiedCommandHandler<T, R>.CreateResultForDuplicateRequest ⇒ ApproveReturnIdentifiedCommandHandler (receiver is ApproveReturnIdentifiedCommandHandler)", text, StringComparison.Ordinal);
        Assert.DoesNotContain("candidates:", text.Split('\n').Where(l => l.Contains("CreateResultForDuplicateRequest", StringComparison.Ordinal)).DefaultIfEmpty("").First(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MessageHandlers_DomainEventRaisedAndPublishedDynamically()
        => Snapshot.Match(await fixture.Queries.MessageHandlersAsync("ReturnApprovedDomainEvent", ct: _ct));

    [Fact]
    public async Task MessageHandlers_GenericWrapper()
        => Snapshot.Match(await fixture.Queries.MessageHandlersAsync("IdentifiedCommand", ct: _ct));

    [Fact]
    public async Task Callers_ContinueThroughSend()
        => Snapshot.Match(await fixture.Queries.CallersAsync("ApproveReturnCommandHandler.Handle", depth: 4, ct: _ct));

    [Fact]
    public async Task Callers_ContinueThroughRaisedDomainEvent()
        => Snapshot.Match(await fixture.Queries.CallersAsync("RefundOnReturnApprovedHandler.Handle", depth: 5, ct: _ct));
}
