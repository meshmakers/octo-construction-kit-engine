namespace Meshmakers.Octo.Runtime.Contracts.Repositories;

/// <summary>
/// Defines the type of delete operation
/// </summary>
public enum DeleteStrategies
{
    /// <summary>
    /// Does not delete the entity, but marks it as archived (<c>RtState.Archived</c>). Its associations are removed.
    /// </summary>
    Archive = 0,

    /// <summary>
    /// Erases the entity and its associations from the repository.
    /// </summary>
    Erase = 1,
}