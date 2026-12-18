using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.ModelCatalogs.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Engine.BlueprintCatalogs;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.CkModelMigrations;

namespace Meshmakers.Octo.Runtime.Engine.Blueprints;

/// <summary>The verdict together with the CK model versions it is based on.</summary>
internal sealed record BlueprintReversibilityJudgement(
    List<BlueprintIrreversibleReason> Reasons,
    Dictionary<string, string> CkModelsBefore,
    Dictionary<string, string> CkModelsAfter);

/// <summary>
/// AB#11302: says before a blueprint operation changes anything whether its CK model part can be undone. Read-only.
/// </summary>
/// <remarks>
/// The migration scripts of a catalog model become known to <see cref="ICkModelMigrationService" /> only while the model is
/// imported. Asking it here would call an update reversible that runs a migration, so the scripts are read from the catalog.
/// Judged is whether a script has steps, not whether they find entities.
/// </remarks>
internal sealed class BlueprintReversibilityJudge(
    IBlueprintCatalogManager blueprintCatalogManager,
    IRuntimeRepositoryProvider repositoryProvider,
    ICkModelUpgradeService ckModelUpgradeService,
    ICatalogService? ckCatalogService,
    ICkMigrationContentProvider? migrationContentProvider)
{
    public async Task<BlueprintReversibilityJudgement> JudgeAsync(string tenantId, BlueprintId? previousVersion,
        IReadOnlyCollection<CkModelIdVersionRange> ckDependencies, CancellationToken cancellationToken)
    {
        var judgement = new BlueprintReversibilityJudgement([], [], []);
        var installed = await repositoryProvider.GetSchemaVersionsAsync(tenantId, cancellationToken).ConfigureAwait(false);
        var migrated = await ckModelUpgradeService.GetInstalledVersionsAsync(tenantId, cancellationToken)
            .ConfigureAwait(false);

        foreach (var dependency in ckDependencies)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var floor = dependency.ModelVersionRange.MinVersion;
            if (floor == null)
            {
                continue;
            }

            var current = Parse(installed.GetValueOrDefault(dependency.Name));
            if (current is { } before)
            {
                judgement.CkModelsBefore[dependency.Name] = before.ToString()!;
            }

            judgement.CkModelsAfter[dependency.Name] =
                (current is { } c && c.CompareTo(floor.Value) >= 0 ? c : floor.Value).ToString()!;

            // The data may be behind the schema: the migration starts at the version the history records.
            var dataVersion = Parse(migrated.GetValueOrDefault(dependency.Name)) ?? current;
            if (dataVersion is { } from && from.CompareTo(floor.Value) < 0)
            {
                await JudgeMigrationAsync(judgement.Reasons, new CkModelId(dependency.Name, floor.Value.ToString()!), from,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        if (previousVersion != null)
        {
            await JudgePreviousVersionAsync(judgement, previousVersion, installed).ConfigureAwait(false);
        }

        return judgement;
    }

    /// <summary>
    /// Judges again what <see cref="JudgeAsync" /> could not know: a service installs its own version of a CK model, which can
    /// be higher than the lowest one the blueprint accepts. Corrects <paramref name="ckModelsAfter" /> and returns the
    /// reasons found for the corrected versions, which replace earlier ones; null when nothing differs.
    /// </summary>
    public async Task<List<BlueprintIrreversibleReason>?> JudgeInstalledAsync(string tenantId, BlueprintId? previousVersion,
        Dictionary<string, string> ckModelsBefore, Dictionary<string, string> ckModelsAfter,
        CancellationToken cancellationToken)
    {
        var installed = await repositoryProvider.GetSchemaVersionsAsync(tenantId, cancellationToken).ConfigureAwait(false);
        var judgement = new BlueprintReversibilityJudgement([], ckModelsBefore, ckModelsAfter);
        var corrected = false;
        foreach (var (name, expected) in ckModelsAfter.ToList())
        {
            if (Parse(expected) is not { } judged || Parse(installed.GetValueOrDefault(name)) is not { } actual
                                                  || actual.CompareTo(judged) <= 0)
            {
                continue;
            }

            corrected = true;
            ckModelsAfter[name] = actual.ToString()!;
            if (Parse(ckModelsBefore.GetValueOrDefault(name)) is { } before)
            {
                await JudgeMigrationAsync(judgement.Reasons, new CkModelId(name, actual.ToString()!), before,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        if (corrected && previousVersion != null)
        {
            await JudgePreviousVersionAsync(judgement, previousVersion, installed).ConfigureAwait(false);
        }

        return corrected ? judgement.Reasons : null;
    }

    /// <summary>
    /// The migrations an unfinished operation already ran: it raised the models from <paramref name="ckModelsBefore" /> to
    /// what is installed now and stopped, so the next attempt finds nothing left to migrate.
    /// </summary>
    public async Task<List<BlueprintIrreversibleReason>> JudgeUnfinishedAsync(string tenantId,
        IReadOnlyDictionary<string, string> ckModelsBefore, CancellationToken cancellationToken)
    {
        var reasons = new List<BlueprintIrreversibleReason>();
        var installed = await repositoryProvider.GetSchemaVersionsAsync(tenantId, cancellationToken).ConfigureAwait(false);
        foreach (var (name, version) in ckModelsBefore)
        {
            if (Parse(version) is { } before && Parse(installed.GetValueOrDefault(name)) is { } actual
                                             && actual.CompareTo(before) > 0)
            {
                await JudgeMigrationAsync(reasons, new CkModelId(name, actual.ToString()!), before, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        return reasons;
    }

    private async Task JudgeMigrationAsync(List<BlueprintIrreversibleReason> reasons, CkModelId target, CkVersion from,
        CancellationToken cancellationToken)
    {
        var scripts = new List<CkMigrationScriptDto>();
        var known = false;
        if (ckCatalogService != null)
        {
            try
            {
                var model = await ckCatalogService.GetAsync(target, new OperationResult(), null, cancellationToken)
                    .ConfigureAwait(false);
                known = model != null;
                scripts.AddRange(model?.Migrations?.Scripts ?? []);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Unknown: reported below unless the service brings the scripts itself.
            }
        }

        if (!known && migrationContentProvider != null &&
            await migrationContentProvider.HasMigrationsAsync(target, cancellationToken).ConfigureAwait(false))
        {
            known = true;
            scripts.AddRange(await migrationContentProvider.GetMigrationsAsync(target, cancellationToken).ConfigureAwait(false));
        }

        if (!known)
        {
            reasons.Add(Reason(BlueprintIrreversibleCause.CkMigration, target.Name,
                $"The CK model {target.FullName} could not be read, so it is not known whether its migration changes data."));
            return;
        }

        var changing = scripts
            .Where(s => s.Steps is { Count: > 0 }
                        && Parse(s.TargetVersion) is { } to && to.CompareTo(from) > 0 && to.CompareTo(target.Version) <= 0)
            .Select(s => $"{s.SourceVersion} -> {s.TargetVersion}")
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (changing.Count > 0)
        {
            reasons.Add(Reason(BlueprintIrreversibleCause.CkMigration, target.Name,
                $"The CK model {target.Name} migrates data ({string.Join(", ", changing)}); migrated data cannot be changed back."));
        }
    }

    private async Task JudgePreviousVersionAsync(BlueprintReversibilityJudgement judgement, BlueprintId previousVersion,
        IReadOnlyDictionary<string, string> installed)
    {
        var lookup = new OperationResult();
        IReadOnlyCollection<CkModelIdVersionRange> accepted;
        try
        {
            var previous = await blueprintCatalogManager.GetAsync(previousVersion, lookup).ConfigureAwait(false);
            if (previous == null || lookup.HasErrors)
            {
                throw new InvalidOperationException("not in the catalog");
            }

            accepted = previous.CkModelDependencies?.ToList() ?? [];
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            judgement.Reasons.Add(Reason(BlueprintIrreversibleCause.PreviousVersionUnavailable, previousVersion.FullName,
                $"The blueprint version {previousVersion.FullName} in effect now cannot be read from the catalog."));
            return;
        }

        foreach (var range in accepted)
        {
            var after = judgement.CkModelsAfter.GetValueOrDefault(range.Name) ?? installed.GetValueOrDefault(range.Name);
            if (Parse(after) is { } version && !range.ModelVersionRange.IsSatisfiedBy(version))
            {
                judgement.Reasons.Add(Reason(BlueprintIrreversibleCause.PreviousVersionRejectsCkModel, range.Name,
                    $"The blueprint version {previousVersion.FullName} accepts {range.FullName}, but {range.Name}-{version} " +
                    "stays installed after the update."));
            }
        }
    }

    private static CkVersion? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        try
        {
            return new CkVersion(text);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    internal static BlueprintIrreversibleReason Reason(BlueprintIrreversibleCause cause, string subject, string message) =>
        new() { Cause = cause, Subject = subject, Message = message };
}
