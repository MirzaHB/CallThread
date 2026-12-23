using MediatR;

namespace Shop.Application.Common;

/// <summary>Wraps a command with a client request id so retries are not processed twice.</summary>
public sealed record IdentifiedCommand<T, R>(T Command, Guid RequestId) : IRequest<R>
    where T : IRequest<R>;

public interface IRequestLog
{
    bool Exists(Guid requestId);

    void Record(Guid requestId);
}

public sealed class InMemoryRequestLog : IRequestLog
{
    private readonly HashSet<Guid> _seen = [];

    public bool Exists(Guid requestId) => _seen.Contains(requestId);

    public void Record(Guid requestId) => _seen.Add(requestId);
}

/// <summary>Skips duplicate requests, otherwise forwards the inner command.</summary>
public abstract class IdentifiedCommandHandler<T, R>(ISender sender, IRequestLog log) : IRequestHandler<IdentifiedCommand<T, R>, R>
    where T : IRequest<R>
{
    public async Task<R> Handle(IdentifiedCommand<T, R> message, CancellationToken cancellationToken)
    {
        if (log.Exists(message.RequestId))
        {
            return CreateResultForDuplicateRequest();
        }

        log.Record(message.RequestId);
        return await sender.Send(message.Command, cancellationToken);
    }

    /// <summary>What a duplicate request returns; a handler can override it (eShop's CreateResultForDuplicateRequest).</summary>
    protected virtual R CreateResultForDuplicateRequest() => default!;
}
