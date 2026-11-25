namespace Violet.Infrastructure.Persistence.Entities;

/// <summary>Records completed setup independently of the owner account's lifetime.</summary>
internal sealed class OwnerBootstrapCompletion
{
    /// <summary>The only key allowed in the completion table.</summary>
    public int Id { get; init; } = OwnerAccount.SingletonId;
}
