namespace Shop.Application.Returns;

/// <summary>A retried approval reports success: the first request already approved the return.</summary>
public sealed partial class ApproveReturnIdentifiedCommandHandler
{
    protected override bool CreateResultForDuplicateRequest() => true;
}
