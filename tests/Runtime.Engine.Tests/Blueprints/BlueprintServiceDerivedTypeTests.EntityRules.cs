using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;
using Meshmakers.Octo.Runtime.Engine.Blueprints;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Blueprints;

/// <summary>The table "What an update does with each entity" of docs/blueprints.md, one or more cases per row.</summary>
public partial class BlueprintServiceDerivedTypeTests
{
    private sealed record Stored(RtCkId<CkTypeId> Type, int Id, string? Name, bool Locked = true, int Value = 1,
        string? Source = "Shop-1.0.0");

    /// <summary>What happens in the modes Safe, Merge and Full.</summary>
    private sealed record Rule(string Safe, string Merge, string Full);

    private sealed record Case(Seed? Old, Seed? New, Stored? Stored, Rule Expected, bool SeedHasNodes = true);

    private const string Added = "added";
    private const string Kept = "kept";
    private const string Written = "written";
    private const string NextToIt = "added next to it";
    private const string Conflict = "conflict";
    private const string Deleted = "deleted";
    private const string StaysDeleted = "stays deleted";

    private static readonly Rule Upsert = new(Kept, Written, Written);
    private static readonly Rule Blocked = new(Conflict, Conflict, Conflict);
    private static readonly Rule Untouched = new(Kept, Kept, Kept);

    private static readonly Dictionary<string, Case> Cases = BuildCases();

    private static Dictionary<string, Case> BuildCases()
    {
        var always = new Rule(Added, Added, Added);
        var gone = new Rule(StaysDeleted, StaysDeleted, StaysDeleted);
        var cases = new Dictionary<string, Case>
        {
            ["01 new"] = new(null, new Seed(Node, 1, "a"), null, always),
            ["02 deleted by the user"] = new(new Seed(Node, 1, "a"), new Seed(Node, 1, "a"), null, always),
            ["13 dropped, base"] = new(new Seed(Node, 1, "a"), null, new Stored(Node, 1, "a"), new Rule(Kept, Kept, Deleted)),
            ["13 dropped, derived"] = new(new Seed(City, 1, "a"), null, new Stored(City, 1, "a"), new Rule(Kept, Kept, Deleted)),
            ["13 dropped, derived, changed"] = new(new Seed(City, 1, "a"), null, new Stored(City, 1, "a", Value: 9),
                new Rule(Kept, Kept, Deleted)),
            ["14 dropped, unlocked"] = new(new Seed(Country, 1, "a"), null, new Stored(Country, 1, "a", Locked: false),
                new Rule(Kept, Kept, Conflict)),
            ["15 no entity of the type or a base type left"] = new(new Seed(City, 1, "a"), null, new Stored(City, 1, "a"),
                Untouched, SeedHasNodes: false),
            ["16 of the tenant"] = new(null, null, new Stored(Node, 1, "a", Source: null), Untouched),
            ["16 of another blueprint"] = new(null, null, new Stored(Country, 1, "a", Source: "Other-1.0.0"), Untouched),
            ["17 of the tenant, same rtId"] = new(null, new Seed(Node, 1, "a"), new Stored(Node, 1, "b", Source: null),
                new Rule(Written, Written, Written)),
            ["17 of another blueprint, same rtId, other type"] = new(null, new Seed(Country, 1, "a"),
                new Stored(Node, 1, "b", Source: "Other-1.0.0"), new Rule(Written, Written, Written)),
            ["18 tenant-owned, new"] = new(null, new Seed(Node, 1, "a", true), null, always),
            ["19 tenant-owned, deleted"] = new(new Seed(Node, 1, "a", true), new Seed(Node, 1, "a", true), null, gone),
            ["19 tenant-owned, deleted, then renamed"] = new(new Seed(Node, 1, "a", true), new Seed(Node, 1, "b", true), null, gone),
            ["19 tenant-owned, deleted, then another type"] = new(new Seed(Node, 1, "a", true), new Seed(Country, 1, "a", true),
                null, gone),
            ["20 tenant-owned, not edited"] = new(new Seed(Node, 1, "a", true), new Seed(Node, 1, "a", true, 2),
                new Stored(Node, 1, "a", Locked: false), Upsert),
            ["21 tenant-owned, edited"] = new(new Seed(Node, 1, "a", true), new Seed(Node, 1, "a", true, 2),
                new Stored(Node, 1, "a", Locked: false, Value: 9), Untouched)
        };

        foreach (var locked in new[] { true, false })
        {
            foreach (var value in new[] { 1, 9 })
            {
                var state = $"{(locked ? "locked" : "unlocked")}, {(value == 1 ? "not changed" : "changed")} by the user";
                var rule = locked ? Upsert : Blocked;
                cases[$"{(locked ? "03" : "04")} same entity, {state}"] = new(new Seed(Country, 1, "a"), new Seed(Country, 1, "a"),
                    new Stored(Country, 1, "a", locked, value), rule);
                cases[$"{(locked ? "05" : "06")} renamed, {state}"] = new(new Seed(Country, 1, "a"), new Seed(Country, 1, "b"),
                    new Stored(Country, 1, "a", locked, value), rule);
                cases[$"{(locked ? "05" : "06")} loses its name, {state}"] = new(new Seed(Node, 1, "a"), new Seed(Node, 1, null),
                    new Stored(Node, 1, "a", locked, value), rule);
                foreach (var (from, to) in new[] { (Node, Country), (Country, Node), (Country, City) })
                {
                    foreach (var name in new[] { "a", "b" })
                    {
                        cases[$"{(locked ? "07" : "08")} {from} becomes {to} named {name}, {state}"] = new(new Seed(from, 1, "a"),
                            new Seed(to, 1, name), new Stored(from, 1, "a", locked, value), rule);
                        cases[$"22 tenant-owned, {from} becomes {to} named {name}, {state}"] = new(new Seed(from, 1, "a", true),
                            new Seed(to, 1, name, true, 2), new Stored(from, 1, "a", locked, value), Untouched);
                    }
                }

                cases[$"22 tenant-owned, renamed, {state}"] = new(new Seed(Node, 1, "a", true), new Seed(Node, 1, "b", true, 2),
                    new Stored(Node, 1, "a", locked, value), Untouched);
                cases[$"22 tenant-owned, other rtId, {state}"] = new(new Seed(Node, 1, "a", true), new Seed(Node, 2, "a", true, 2),
                    new Stored(Node, 1, "a", locked, value), Untouched);
                cases[$"{(locked ? "09" : "10")} other rtId, {state}"] = new(new Seed(Node, 1, "a"), new Seed(Node, 2, "a"),
                    new Stored(Node, 1, "a", locked, value), locked ? new Rule(Kept, NextToIt, NextToIt) : Blocked);
                var dropped = new Rule(Added, Added, $"{Added}, {(locked ? Deleted : Conflict)}");
                cases[$"11 other rtId and type, {state}"] = new(new Seed(Country, 1, "a"), new Seed(Node, 2, "a"),
                    new Stored(Country, 1, "a", locked, value), dropped);
                cases[$"12 other collection, {state}"] = new(new Seed(Node, 1, "a"), new Seed(Invoice, 1, "a"),
                    new Stored(Node, 1, "a", locked, value), dropped);
            }
        }

        return cases;
    }

    private static TheoryData<string> Names(Func<Case, bool> filter)
    {
        var data = new TheoryData<string>();
        foreach (var name in Cases.Where(c => filter(c.Value)).Select(c => c.Key).Order(StringComparer.Ordinal))
        {
            data.Add(name);
        }

        return data;
    }

    public static TheoryData<string, BlueprintUpdateMode> EveryCase()
    {
        var data = new TheoryData<string, BlueprintUpdateMode>();
        foreach (var name in Cases.Keys.Order(StringComparer.Ordinal))
        {
            data.Add(name, BlueprintUpdateMode.Safe);
            data.Add(name, BlueprintUpdateMode.Merge);
            data.Add(name, BlueprintUpdateMode.Full);
        }

        return data;
    }

    public static TheoryData<string> EveryConflict() => Names(c => c.Expected.Full.Contains(Conflict));

    public static TheoryData<string> EveryTenantOwnedCase() => Names(c => c.New is { TenantOwned: true });

    private Case GivenCase(string name)
    {
        var testCase = Cases[name];
        var other = testCase.SeedHasNodes ? new Seed(Node, 99, "other") : new Seed(Invoice, 98, "bill");
        _seeds[V1.FullName] = testCase.Old == null ? [other] : [other, testCase.Old];
        _seeds[V2.FullName] = testCase.New == null ? [other] : [other, testCase.New];
        GivenTenant(other.Type, other.Id, other.Name);
        if (testCase.Stored is { } stored)
        {
            GivenTenant(stored.Type, stored.Id, stored.Name, stored.Locked, stored.Source, stored.Value);
        }

        return testCase;
    }

    [Theory]
    [MemberData(nameof(EveryCase))]
    public async Task EveryRowOfTheTable(string name, BlueprintUpdateMode mode)
    {
        var testCase = GivenCase(name);
        var stored = testCase.Stored;
        var expected = mode switch
        {
            BlueprintUpdateMode.Safe => testCase.Expected.Safe,
            BlueprintUpdateMode.Merge => testCase.Expected.Merge,
            _ => testCase.Expected.Full
        };

        var preview = await CreateService().PreviewUpdateAsync(TenantId, V2, mode, Ct);
        var result = await CreateService().ApplyUpdateAsync(TenantId, V2, mode,
            new BlueprintUpdateOptions { ContinueOnError = true }, Ct);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var effects = new List<string>();
        if (testCase.New is { } seed && _imported.Contains(Id(seed.Id)))
        {
            var ofThisBlueprint = stored?.Source == V1.FullName;
            effects.Add(stored == null || (ofThisBlueprint && preview.EntitiesToAdd == 1) ? Added
                : stored.Id == seed.Id ? Written : NextToIt);
        }

        if (_erased.Count > 0)
        {
            effects.Add(Deleted);
            Assert.Equal((stored!.Type, Id(stored.Id)), Assert.Single(_erased));
        }

        if (result.TenantOwnedStaysDeleted.Count > 0)
        {
            effects.Add(StaysDeleted);
        }

        if (preview.Conflicts.Count > 0)
        {
            effects.Add(Conflict);
            var conflict = Assert.Single(preview.Conflicts);
            Assert.Equal((Id(stored!.Id).ToString(), stored.Type.ToString()), (conflict.EntityId, conflict.EntityCkTypeId));
            Assert.Equal(expected == Conflict && testCase.New != null ? ConflictType.UserModified : ConflictType.DeleteModified,
                conflict.ConflictType);
        }

        Assert.Equal(expected, effects.Count == 0 ? Kept : string.Join(", ", effects));
        Assert.Equal(_erased.Count, preview.EntitiesToDelete);
        Assert.Equal(
            (preview.EntitiesToAdd, preview.EntitiesToUpdate, preview.EntitiesUnchanged, preview.EntitiesToDelete),
            (result.EntitiesAdded, result.EntitiesUpdated, result.EntitiesUnchanged, result.EntitiesDeleted));
    }

    /// <summary>The operator decides for the blueprint: the same entity is written or deleted, once.</summary>
    [Theory]
    [MemberData(nameof(EveryConflict))]
    public async Task EveryConflictOfTheTable_CanBeResolvedForTheBlueprint(string name)
    {
        var testCase = GivenCase(name);
        var stored = testCase.Stored!;

        await UpdateAsync(BlueprintUpdateMode.Full, new BlueprintUpdateOptions
        {
            ConflictResolutions = new Dictionary<string, ConflictResolution>
            {
                [Id(stored.Id).ToString()] = ConflictResolution.KeepBlueprint
            }
        });

        if (testCase.New is { } seed)
        {
            Assert.Single(_imported, i => i.Equals(Id(seed.Id)));
        }

        if (testCase.Expected == Blocked)
        {
            Assert.Empty(_erased);
        }
        else
        {
            Assert.Equal((stored.Type, Id(stored.Id)), Assert.Single(_erased));
        }
    }

    private void GivenInstallOrder() =>
        A.CallTo(() => _resolver.ResolveAsync(V2, A<CancellationToken>._)).Returns(new BlueprintResolutionResult
        {
            RootBlueprintId = V2,
            Success = true,
            Conflicts = [],
            InstallOrder = [new BlueprintMetaRootDto { BlueprintId = V2, SeedDataPath = "seed.yaml" }],
            DependencyRanges = new Dictionary<string, List<BlueprintIdVersionRange>>()
        });

    private async Task InstallAsync()
    {
        GivenInstallOrder();

        var result = await CreateService().ApplyBlueprintAsync(TenantId, V2, force: false, Ct);

        Assert.True(result.IsSuccess, string.Join("; ", result.OperationResult.Messages.Select(m => m.MessageText)));
    }

    /// <summary>An install over another version follows the same rule for tenant-owned seed entities.</summary>
    [Theory]
    [MemberData(nameof(EveryTenantOwnedCase))]
    public async Task InstallOverAnotherVersion_FollowsTheTenantOwnedRows(string name)
    {
        var testCase = GivenCase(name);
        await InstallAsync();

        Assert.Equal(testCase.Expected.Merge is Added or Written, _imported.Contains(Id(testCase.New!.Id)));
    }

    /// <summary>The rtId decides before the name, else the seed of one entity would be compared with the other one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoEntitiesExchangeTheirNames_EachIsJudgedByItsRtId(bool firstLocked)
    {
        _seeds[V2.FullName] = [new(Node, 1, "b"), new(Node, 2, "a")];
        GivenTenant(Node, 1, "a", locked: firstLocked);
        GivenTenant(Node, 2, "b");

        var preview = await CreateService().PreviewUpdateAsync(TenantId, V2, BlueprintUpdateMode.Full, Ct);
        await UpdateAsync(BlueprintUpdateMode.Full, new BlueprintUpdateOptions { ContinueOnError = true });

        string[] conflicts = firstLocked ? [] : [Id(1).ToString()];
        OctoObjectId[] imported = firstLocked ? [Id(1), Id(2)] : [Id(2)];
        Assert.Equal(conflicts, preview.Conflicts.Select(c => c.EntityId));
        Assert.Equal(imported, _imported.Order());
    }

    /// <summary>The name of an entity the seed renames is free for a new one.</summary>
    [Fact]
    public async Task ANewEntityTakesTheNameOfARenamedOne_AndIsAdded()
    {
        _seeds[V2.FullName] = [new(Node, 1, "b"), new(Node, 2, "a")];
        GivenTenant(Node, 1, "a", locked: false);

        var preview = await CreateService().PreviewUpdateAsync(TenantId, V2, BlueprintUpdateMode.Merge, Ct);

        Assert.Equal(Id(1).ToString(), Assert.Single(preview.Conflicts).EntityId);
        Assert.Equal(1, preview.EntitiesToAdd);
    }

    [Fact]
    public async Task Preview_NamesTheNewNameAndType_AlthoughNoAttributeChanges()
    {
        _seeds[V2.FullName] = [new(Country, 1, "b")];
        GivenTenant(Node, 1, "a");

        var preview = await CreateService().PreviewUpdateAsync(TenantId, V2, BlueprintUpdateMode.Merge, Ct);

        Assert.Equal((0, 1, 0), (preview.EntitiesToAdd, preview.EntitiesToUpdate, preview.EntitiesUnchanged));
        var note = Assert.Single(preview.Changes).Note!;
        Assert.Contains("Test/Node", note);
        Assert.Contains("Test/Country", note);
        Assert.Contains("'b'", note);
    }

    [Fact]
    public async Task SameRtIdInTwoCollections_EachConflictDeletesItsOwnEntity()
    {
        _seeds[V2.FullName] = [new(Node, 9, "x"), new(Invoice, 9, "y")];
        GivenTenant(Node, 1, "old-node", locked: false);
        GivenTenant(Invoice, 1, "old-bill", locked: false);

        await UpdateAsync(BlueprintUpdateMode.Full, new BlueprintUpdateOptions
        {
            ConflictResolutions = new Dictionary<string, ConflictResolution> { [Id(1).ToString()] = ConflictResolution.KeepBlueprint }
        });

        Assert.Equal([(Invoice, Id(1)), (Node, Id(1))], _erased.OrderBy(e => e.Type.ToString(), StringComparer.Ordinal));
    }

    /// <summary>When it is unknown whether the tenant holds an entity, it is not written.</summary>
    [Fact]
    public async Task TheCollectionCannotBeRead_NothingOfThatTypeIsWritten()
    {
        _seeds[V2.FullName] = [new(Country, 1, "a")];
        GivenTenant(Node, 1, "a", locked: false);
        A.CallTo(() => _repository.GetRtEntitiesByIdAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                A<IReadOnlyList<OctoObjectId>>._, A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
            .Throws(new InvalidOperationException("no read"));

        var preview = await CreateService().PreviewUpdateAsync(TenantId, V2, BlueprintUpdateMode.Merge, Ct);
        await CreateService().ApplyUpdateAsync(TenantId, V2, BlueprintUpdateMode.Merge, null, Ct);

        Assert.Contains(preview.Warnings, w => w.Contains("Could not query tenant entities"));
        Assert.Empty(_imported);
    }

    /// <summary>Associations store the type of both ends; they follow an entity to its new type, also those of other entities.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEntityGetsAnotherType_ItsAssociationsFollow(bool install)
    {
        _seeds[V2.FullName] = [new(Country, 1, "a"), new(Country, 2, "b"), new(Node, 3, "c")];
        GivenTenant(Node, 1, "a");
        GivenTenant(Node, 2, "b", locked: false);
        GivenTenant(Node, 3, "c");
        RtAssociation Edge(int id, int origin, int target) => new()
        {
            AssociationId = Id(id), OriginRtId = Id(origin), OriginCkTypeId = Node, TargetRtId = Id(target), TargetCkTypeId = Node
        };
        RtAssociation[] stored = [Edge(101, 1, 3), Edge(102, 3, 1), Edge(103, 2, 3)];
        A.CallTo(() => _repository.GetRtAssociationsAsync(A<IOctoSession>._, A<RtEntityId>._, A<RtAssociationExtendedQueryOptions>._))
            .ReturnsLazily((IOctoSession _, RtEntityId id, RtAssociationExtendedQueryOptions options) =>
            {
                var set = A.Fake<IResultSet<RtAssociation>>();
                A.CallTo(() => set.Items).Returns(stored.Where(a => options.Direction == GraphDirections.Outbound
                    ? a.OriginRtId.Equals(id.RtId) && a.OriginCkTypeId.Equals(id.CkTypeId)
                    : a.TargetRtId.Equals(id.RtId) && a.TargetCkTypeId.Equals(id.CkTypeId)).ToList());
                return Task.FromResult(set);
            });
        var written = new List<RtAssociation>();
        A.CallTo(() => _repository.BulkRtAssociationsAsync(A<IOctoSession>._, A<IEnumerable<RtAssociation>>._, A<BulkOperationOptions>._))
            .Invokes((IOctoSession _, IEnumerable<RtAssociation> edges, BulkOperationOptions _) =>
            {
                Assert.Empty(_imported); // before the import, which would take them for already there
                written.AddRange(edges);
            });

        List<(OctoObjectId, RtCkId<CkTypeId>, RtCkId<CkTypeId>)> expected = [(Id(101), Country, Node), (Id(102), Node, Country)];
        if (install)
        {
            _seeds[V1.FullName] = [];
            await InstallAsync();
            expected.Add((Id(103), Country, Node)); // an install writes every product-owned entity
        }
        else
        {
            await UpdateAsync(BlueprintUpdateMode.Merge, new BlueprintUpdateOptions { ContinueOnError = true });
        }

        Assert.Equal(expected, written.Select(a => (a.AssociationId, a.OriginCkTypeId, a.TargetCkTypeId)).OrderBy(a => a.AssociationId));
    }

    private List<RtAssociation> GivenAssociations(params RtAssociation[] associations)
    {
        var stored = associations.ToList();
        A.CallTo(() => _repository.GetRtAssociationsAsync(A<IOctoSession>._, A<RtEntityId>._, A<RtAssociationExtendedQueryOptions>._))
            .ReturnsLazily((IOctoSession _, RtEntityId id, RtAssociationExtendedQueryOptions options) =>
            {
                var set = A.Fake<IResultSet<RtAssociation>>();
                A.CallTo(() => set.Items).Returns(stored.Where(a => options.Direction == GraphDirections.Outbound
                    ? a.OriginRtId.Equals(id.RtId) && a.OriginCkTypeId.Equals(id.CkTypeId)
                    : a.TargetRtId.Equals(id.RtId) && a.TargetCkTypeId.Equals(id.CkTypeId)).Select(Copy).ToList());
                return Task.FromResult(set);
            });
        A.CallTo(() => _repository.DeleteRtAssociationsByIdAsync(A<IOctoSession>._, A<IEnumerable<OctoObjectId>>._))
            .Invokes((IOctoSession _, IEnumerable<OctoObjectId> ids) =>
            {
                var deleted = ids.ToHashSet();
                stored.RemoveAll(a => deleted.Contains(a.AssociationId));
            });
        A.CallTo(() => _repository.BulkRtAssociationsAsync(A<IOctoSession>._, A<IEnumerable<RtAssociation>>._, A<BulkOperationOptions>._))
            .Invokes((IOctoSession _, IEnumerable<RtAssociation> edges, BulkOperationOptions _) => stored.AddRange(edges.Select(Copy)));
        return stored;

        static RtAssociation Copy(RtAssociation a) => new()
        {
            AssociationId = a.AssociationId, OriginRtId = a.OriginRtId, OriginCkTypeId = a.OriginCkTypeId,
            TargetRtId = a.TargetRtId, TargetCkTypeId = a.TargetCkTypeId
        };
    }

    /// <summary>
    /// Row 23: the associations have the type the entity is stored with after the import, whether it failed before or after
    /// its commit (an archive column or formula is changed after it).
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TheImportFails_AssociationsHaveTheStoredType(bool install, bool committed)
    {
        _seeds[V1.FullName] = [];
        _seeds[V2.FullName] = [new(Country, 1, "a"), new(Node, 3, "c")];
        GivenTenant(Node, 1, "a");
        GivenTenant(Node, 3, "c");
        var stored = GivenAssociations(
            new RtAssociation { AssociationId = Id(101), OriginRtId = Id(1), OriginCkTypeId = Node, TargetRtId = Id(3), TargetCkTypeId = Node },
            new RtAssociation { AssociationId = Id(102), OriginRtId = Id(3), OriginCkTypeId = Node, TargetRtId = Id(1), TargetCkTypeId = Node });
        A.CallTo(() => _import.ImportModelAsync(A<IRuntimeRepository>._, A<RtModelRootTcDto>._, A<ImportStrategy>._,
                A<CancellationToken?>._, A<RtImportBlankingPolicy>._, A<IReadOnlyCollection<RtImportBlankingConfirmation>?>._))
            .Invokes(() =>
            {
                if (committed)
                {
                    _tenant.RemoveAll(t => t.RtId.Equals(Id(1)));
                    GivenTenant(Country, 1, "a");
                }
            })
            .ThrowsAsync(new InvalidOperationException("import failed"));

        string errors;
        if (install)
        {
            GivenInstallOrder();
            var installed = await CreateService().ApplyBlueprintAsync(TenantId, V2, force: false, Ct);
            errors = string.Join("; ", installed.OperationResult.Messages.Select(m => m.MessageText));
        }
        else
        {
            var updated = await CreateService().ApplyUpdateAsync(TenantId, V2, BlueprintUpdateMode.Merge, null, Ct);
            Assert.False(updated.Success);
            errors = string.Join("; ", updated.Errors);
        }

        Assert.Contains("import failed", errors);
        var type = committed ? Country : Node;
        Assert.Equal([(Id(101), type, Node), (Id(102), Node, type)],
            stored.Select(a => (a.AssociationId, a.OriginCkTypeId, a.TargetCkTypeId)).OrderBy(a => a.AssociationId));
    }

    /// <summary>Row 24: the preview could not see the entity, so nobody could decide; the result names it.</summary>
    [Theory]
    [InlineData(BlueprintUpdateMode.Safe)]
    [InlineData(BlueprintUpdateMode.Merge)]
    [InlineData(BlueprintUpdateMode.Full)]
    public async Task AConflictIsFoundOnlyAfterTheCkModels_IsKeptAndNamed(BlueprintUpdateMode mode)
    {
        _seeds[V2.FullName] = [new(Node, 1, "a"), new(Invoice, 2, "bill", Value: 5)];
        GivenTenant(Node, 1, "a");
        GivenTenant(Invoice, 2, "bill", locked: false);
        var modelsInstalled = false;
        A.CallTo(() => _repository.LoadCacheForTenantAsync(A<ICkCacheService>._)).Invokes(() => modelsInstalled = true);
        A.CallTo(() => _repository.GetRtEntitiesByTypeAsync(A<IOctoSession>._, Invoice, A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
            .ReturnsLazily(() =>
            {
                if (!modelsInstalled)
                {
                    throw new InvalidOperationException("type not installed");
                }

                var set = A.Fake<IResultSet<RtEntity>>();
                A.CallTo(() => set.Items).Returns(_tenant.Where(t => IsA(t, Invoice)).ToList());
                return Task.FromResult(set);
            });

        var result = await CreateService().ApplyUpdateAsync(TenantId, V2, mode, null, Ct);

        Assert.DoesNotContain(Id(2), _imported);
        Assert.Equal(1, result.EntitiesSkipped);
        Assert.Contains("'bill'", Assert.Single(result.Warnings, w => w.Contains("Conflict found only after")));
    }

    /// <summary>A conflict the preview showed was accepted with ContinueOnError and needs no second message.</summary>
    [Fact]
    public async Task AConflictOfThePreview_IsNotNamedAsALateOne()
    {
        _seeds[V2.FullName] = [new(Node, 1, "a")];
        GivenTenant(Node, 1, "a", locked: false);

        var result = await UpdateAsync(BlueprintUpdateMode.Merge, new BlueprintUpdateOptions { ContinueOnError = true });

        Assert.DoesNotContain(result.Warnings, w => w.Contains("Conflict found only after"));
    }

    /// <summary>Row 25: another type is an edit, also when every value of the seed type is the same.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(9)]
    public async Task Uninstall_KeepsATenantOwnedEntityStoredUnderAnotherType(int value)
    {
        _seeds[V1.FullName] = [new(Node, 1, "a", TenantOwned: true), new(Node, 2, "b", TenantOwned: true)];
        GivenTenant(Country, 1, "a", locked: false, value: value);
        GivenTenant(Node, 2, "b", locked: false);

        var result = await CreateService().UninstallAsync(TenantId, V1.Name, cascade: false, Ct);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal([(Node, Id(2))], _erased);
        var kept = Assert.Single(result.TenantOwnedKept);
        Assert.Equal((Id(1).ToString(), BlueprintTenantOwnedKeptReason.NotComparable), (kept.EntityId, kept.Reason));
    }

    /// <summary>A migration step names its target like the seed does: exactly the named type goes before derived types.</summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task MigrationStep_ByName_TakesTheNamedTypeFirst_AndWritesUnderTheStoredType(bool baseEntityExists, int expected)
    {
        if (baseEntityExists)
        {
            GivenTenant(Node, 1, "same");
        }

        GivenTenant(Country, 2, "same");
        var executor = new BlueprintMigrationExecutor(_repositoryProvider, () => _import, _cache,
            NullLogger<BlueprintMigrationExecutor>.Instance);

        var result = await executor.ExecuteAsync(TenantId, new BlueprintMigrationDto
        {
            SourceVersion = "1.0.0",
            TargetVersion = "2.0.0",
            Steps =
            [
                new MigrationStepDto
                {
                    StepId = "delete", Action = MigrationActionType.Delete,
                    Target = new EntityTargetDto { CkTypeId = Node.ToString(), RtWellKnownName = "same", BlueprintSourceOnly = false }
                }
            ]
        }, null, Ct);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal((expected == 1 ? Node : Country, Id(expected)), Assert.Single(_erased));
    }
}
