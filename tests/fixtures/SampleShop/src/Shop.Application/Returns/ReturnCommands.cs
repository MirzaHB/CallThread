using MediatR;
using Shop.Application.Common;

namespace Shop.Application.Returns;

public sealed record ApproveReturnCommand(Guid ReturnId) : IRequest<bool>;

public sealed record CancelReturnCommand(Guid ReturnId) : IRequest<bool>;

public sealed class ApproveReturnCommandHandler(IReturnRepository returns) : IRequestHandler<ApproveReturnCommand, bool>
{
    public async Task<bool> Handle(ApproveReturnCommand command, CancellationToken cancellationToken)
    {
        var request = await returns.FindAsync(command.ReturnId, cancellationToken);
        if (request is null) return false;
        request.Approve();
        await returns.SaveAsync(request, cancellationToken);
        return true;
    }
}

public sealed class CancelReturnCommandHandler(IReturnRepository returns) : IRequestHandler<CancelReturnCommand, bool>
{
    public async Task<bool> Handle(CancelReturnCommand command, CancellationToken cancellationToken)
    {
        var request = await returns.FindAsync(command.ReturnId, cancellationToken);
        if (request is null) return false;
        request.Cancel();
        await returns.SaveAsync(request, cancellationToken);
        return true;
    }
}

public sealed partial class ApproveReturnIdentifiedCommandHandler(ISender sender, IRequestLog log)
    : IdentifiedCommandHandler<ApproveReturnCommand, bool>(sender, log);

public sealed class CancelReturnIdentifiedCommandHandler(ISender sender, IRequestLog log)
    : IdentifiedCommandHandler<CancelReturnCommand, bool>(sender, log);

public sealed class InMemoryReturnRepository(IPublisher publisher) : IReturnRepository
{
    private readonly Dictionary<Guid, ReturnRequest> _items = [];

    public Task<ReturnRequest?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        Task.FromResult(_items.GetValueOrDefault(id));

    public async Task SaveAsync(ReturnRequest request, CancellationToken cancellationToken)
    {
        _items[request.Id] = request;
        await publisher.DispatchDomainEventsAsync([request], cancellationToken);
    }
}
