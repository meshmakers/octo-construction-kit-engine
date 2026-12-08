using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;

namespace Meshmakers.Octo.Runtime.Contracts.Blueprints;

/// <summary>
///     Judges the seed entities of a blueprint before a blueprint operation writes anything to the tenant. The host
///     implements it where it knows what the blueprint engine does not: who asked for the operation and which seed
///     entities need which permission (for example a pipeline role grant for every adapter of the tenant, which only a
///     caller with <c>UserManagement</c> may install).
/// </summary>
/// <remarks>
///     <para>
///         Same pattern as <see cref="IBlueprintCkUpgradeGuard" />: the engine asks, the host decides. The engine calls
///         every registered guard for every blueprint whose seed the operation imports - the root blueprint and every
///         transitive dependency blueprint an install brings in, and the target version of an update - before the first
///         CK model, entity or installation record is written. A host that registers no guard runs blueprints unguarded,
///         as before.
///     </para>
///     <para>
///         Fail closed: a refusal stops the operation (nothing is written), and so does an exception thrown by a guard.
///     </para>
/// </remarks>
public interface IBlueprintSeedGuard
{
    /// <summary>
    ///     Judges the seed of one blueprint.
    /// </summary>
    /// <param name="context">The operation, the blueprint and its seed entities (blueprint stamp applied).</param>
    /// <param name="cancellationToken">Cancels the evaluation.</param>
    /// <returns>The refusals; empty when the seed may be imported.</returns>
    /// <exception cref="Exception">A failure to judge propagates: the operation fails closed.</exception>
    Task<IReadOnlyList<BlueprintSeedGuardRefusal>> EvaluateAsync(BlueprintSeedGuardContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>
///     The blueprint operation that asks an <see cref="IBlueprintSeedGuard" />.
/// </summary>
public enum BlueprintSeedGuardOperation
{
    /// <summary>First install of the blueprint, or of a dependency it brings in.</summary>
    Install,

    /// <summary>A forced re-apply (<c>InstallBlueprint --force</c>) or an install over another installed version.</summary>
    ReApply,

    /// <summary>An update to another version (<c>UpdateBlueprint</c>).</summary>
    Update
}

/// <summary>
///     What an <see cref="IBlueprintSeedGuard" /> judges: one blueprint's seed in one operation.
/// </summary>
public sealed class BlueprintSeedGuardContext
{
    /// <summary>The tenant the operation writes to.</summary>
    public required string TenantId { get; init; }

    /// <summary>The blueprint the caller asked for (the root of an install, the target of an update).</summary>
    public required BlueprintId RequestedBlueprintId { get; init; }

    /// <summary>The blueprint whose seed is judged: the requested one or a transitive dependency of it.</summary>
    public required BlueprintId BlueprintId { get; init; }

    /// <summary>The kind of operation.</summary>
    public required BlueprintSeedGuardOperation Operation { get; init; }

    /// <summary>
    ///     The seed entities as the operation would import them (variables resolved, blueprint stamp applied). Read
    ///     only: a guard must not change them.
    /// </summary>
    public required IReadOnlyList<RtEntityTcDto> Entities { get; init; }

    private readonly List<BlueprintSeedGuardRefusal> _warnings = [];

    /// <summary>
    ///     Findings a guard reports without refusing the seed (for example a pipeline role grant that names an adapter
    ///     the tenant does not have yet). The engine adds each one to the operation result as a warning (message 58);
    ///     a warning never stops the operation.
    /// </summary>
    public IReadOnlyList<BlueprintSeedGuardRefusal> Warnings => _warnings;

    /// <summary>Reports a finding that does not stop the operation (see <see cref="Warnings" />).</summary>
    public void AddWarning(BlueprintSeedGuardRefusal warning)
    {
        ArgumentNullException.ThrowIfNull(warning);
        lock (_warnings)
        {
            _warnings.Add(warning);
        }
    }
}

/// <summary>
///     One reason why a seed may not be imported. Language-neutral data plus an English <see cref="Message" />.
/// </summary>
public sealed class BlueprintSeedGuardRefusal
{
    /// <summary>Full id of the blueprint whose seed is refused.</summary>
    public string BlueprintId { get; init; } = string.Empty;

    /// <summary>CK type of the refused entity, e.g. <c>System.Communication/PipelineRoleGrant</c>.</summary>
    public string CkTypeId { get; init; } = string.Empty;

    /// <summary>Well-known name of the refused entity, else its rtId.</summary>
    public string EntityKey { get; init; } = string.Empty;

    /// <summary>Stable reason code, e.g. <c>UserManagementRequired</c>. Kept as text: new codes must not break clients.</summary>
    public string Reason { get; init; } = string.Empty;

    /// <summary>English description for logs and API answers; never holds a secret.</summary>
    public string Message { get; init; } = string.Empty;
}
