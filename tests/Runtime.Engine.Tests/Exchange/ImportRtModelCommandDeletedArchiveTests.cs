using FakeItEasy;

using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.AuditTrails;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.Serialization;
using Meshmakers.Octo.Runtime.Contracts.StreamData;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;
using Meshmakers.Octo.Runtime.Engine.Exchange;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;

using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Exchange;

/// <summary>
///     Deleting a stream data archive drops its table and only sets the entity to archived; its status stays Activated.
///     An upsert that brings the archive back must not carry that status over, or an activated archive without a table is
///     the result. The same holds for the runtime members of its columns, which describe the dropped table.
/// </summary>
public class ImportRtModelCommandDeletedArchiveTests
{
    private const string Tenant = "tenant1";
    private const string Model = "System.StreamData-1.0.0";

    private static readonly CkId<CkTypeId> ArchiveType = new($"{Model}/Archive");
    private static readonly CkId<CkRecordId> ColumnRecord = new($"{Model}/CkArchiveColumn");
    private static readonly DateTime ActivatedAt = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    private readonly IRuntimeRepository _repository = A.Fake<IRuntimeRepository>();
    private readonly ICkCacheService _cache = A.Fake<ICkCacheService>();
    private readonly List<RtEntity> _written = [];

    public ImportRtModelCommandDeletedArchiveTests()
    {
        var column = new CkRecordGraph(ColumnRecord, false, false, [], null, [], [], new[]
        {
            Attr("CkArchiveColumn.Path", "Path", AttributeValueTypesDto.String),
            Attr("CkArchiveColumn.Name", "Name", AttributeValueTypesDto.String),
            Attr("CkArchiveColumn.Formula", "Formula", AttributeValueTypesDto.String),
            Attr("CkArchiveColumn.ComputedVersion", "ComputedVersion", AttributeValueTypesDto.Int,
                AttributeOwnershipDto.RuntimeState),
            Attr("CkArchiveColumn.PendingFormula", "PendingFormula", AttributeValueTypesDto.String,
                AttributeOwnershipDto.RuntimeState)
        }.ToDictionary(a => a.CkAttributeId), "column");
        var archive = new CkTypeGraph(ArchiveType, isAbstract: false, isFinal: false, isCollectionRoot: true,
            baseTypes: [], derivedFromCkTypeId: null, definingCollectionRootCkTypeId: null, derivedTypes: [],
            definedAttributes: [], allAttributes: new[]
            {
                Attr("Archive.Status", "Status", AttributeValueTypesDto.Int, AttributeOwnershipDto.RuntimeState),
                Attr("Archive.FirstActivatedAt", "FirstActivatedAt", AttributeValueTypesDto.DateTime,
                    AttributeOwnershipDto.RuntimeState),
                Attr("Archive.Columns", "Columns", AttributeValueTypesDto.RecordArray, recordId: ColumnRecord)
            }.ToDictionary(a => a.CkAttributeId),
            indexes: [], associations: new CkGraphDirectedAssociations([]), description: "archive",
            enableChangeStreamPreAndPostImages: false);

        A.CallTo(() => _cache.IsTenantLoaded(Tenant)).Returns(true);
        A.CallTo(() => _cache.EnsureModelIdRanges(Tenant, A<IEnumerable<CkModelIdVersionRange>>._))
            .Returns(new List<CkModelIdVersionRange>());
        CkTypeGraph? outType;
        A.CallTo(() => _cache.GetRtCkType(Tenant, ArchiveType.ToRtCkId())).Returns(archive);
        A.CallTo(() => _cache.TryGetRtCkType(Tenant, ArchiveType.ToRtCkId(), out outType)).Returns(true)
            .AssignsOutAndRefParameters(archive);
        CkRecordGraph? outRecord;
        A.CallTo(() => _cache.GetRtCkRecord(Tenant, ColumnRecord.ToRtCkId())).Returns(column);
        A.CallTo(() => _cache.TryGetRtCkRecord(Tenant, ColumnRecord.ToRtCkId(), out outRecord)).Returns(true)
            .AssignsOutAndRefParameters(column);

        A.CallTo(() => _repository.TenantId).Returns(Tenant);
        A.CallTo(() => _repository.GetSessionAsync()).Returns(Task.FromResult(A.Fake<IOctoSession>()));
        A.CallTo(() => _repository.CreateTransientRtEntityByRtCkIdAsync(A<RtCkId<CkTypeId>>._))
            .ReturnsLazily(call => Task.FromResult(new RtEntity(call.GetArgument<RtCkId<CkTypeId>>(0)!,
                OctoObjectId.GenerateNewId())));
        A.CallTo(() => _repository.BulkInsertRtEntitiesAsync(A<IOctoSession>._, A<IEnumerable<RtEntity>>._,
                A<BulkOperationOptions>._))
            .Invokes(call => _written.AddRange(call.GetArgument<IEnumerable<RtEntity>>(1)!));
    }

    private static CkTypeAttributeGraph Attr(string id, string name, AttributeValueTypesDto type,
        AttributeOwnershipDto ownership = AttributeOwnershipDto.SeedOwned, CkId<CkRecordId>? recordId = null)
    {
        var attributeId = new CkId<CkAttributeId>($"{Model}/{id}");
        return new CkTypeAttributeGraph(attributeId,
            new CkTypeAttributeDto { CkAttributeId = attributeId, AttributeName = name, IsOptional = true },
            new CkAttributeGraph(attributeId, new CkAttributeDto
            {
                AttributeId = id, ValueType = type, Ownership = ownership, ValueCkRecordId = recordId
            }));
    }

    private static RtAttributeTcDto Value(string id, object? value) =>
        new() { Id = new CkId<CkAttributeId>($"{Model}/{id}").ToRtCkId(), Value = value };

    /// <summary>The archive as its delete leaves it (<paramref name="state" /> archived), or a live one.</summary>
    private RtEntity GivenStoredArchive(RtState state)
    {
        var computed = new RtRecord { CkRecordId = ColumnRecord.ToRtCkId() };
        computed.SetAttributeRawValue("Name", "sum");
        computed.SetAttributeRawValue("Formula", "a + b");
        computed.SetAttributeRawValue("ComputedVersion", 3);
        computed.SetAttributeRawValue("PendingFormula", "a - b");
        var archive = new RtEntity(ArchiveType.ToRtCkId(), OctoObjectId.GenerateNewId(), new Dictionary<string, object?>
        {
            ["Status"] = (int)CkArchiveStatus.Activated, ["FirstActivatedAt"] = ActivatedAt,
            ["Columns"] = new List<RtRecord> { computed }
        }) { RtWellKnownName = "meters", RtState = state };
        // Like the repository: an archived entity is returned only when the read includes archived ones.
        A.CallTo(() => _repository.GetRtEntitiesByIdAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                A<IReadOnlyList<OctoObjectId>>._, A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
            .ReturnsLazily(call =>
            {
                var includeArchived = call.GetArgument<RtEntityQueryOptions>(3)?.GlobalFilter?.IncludeArchived ?? false;
                List<RtEntity> visible = includeArchived || state != RtState.Archived ? [archive] : [];
                return Task.FromResult<IResultSet<RtEntity>>(new ResultSet<RtEntity>(visible, visible.Count, null, null));
            });
        return archive;
    }

    private async Task<RtEntity> UpsertSeedOf(RtEntity archive)
    {
        var seed = new RtEntityTcDto
        {
            RtId = archive.RtId, CkTypeId = archive.CkTypeId!, RtWellKnownName = "meters",
            Attributes =
            [
                Value("Archive.Status", (int)CkArchiveStatus.Disabled),
                Value("Archive.Columns", new List<object>
                {
                    new RtRecordTcDto
                    {
                        CkRecordId = ColumnRecord.ToRtCkId(),
                        Attributes = [Value("CkArchiveColumn.Name", "sum"), Value("CkArchiveColumn.Formula", "a + b")]
                    }
                })
            ]
        };
        var command = new ImportRtModelCommand(NullLogger<ImportRtModelCommand>.Instance, _cache,
            A.Fake<IRtYamlSerializer>(), A.Fake<IRtJsonSerializer>(), A.Fake<IRtImportAuditTrail>(),
            new RtImportOptions(), A.Fake<IDataPermissionResolver>(), A.Fake<IAuditEventSink>());

        await command.ImportModelAsync(_repository, new RtModelRootTcDto { Entities = [seed] }, ImportStrategy.Upsert);

        return Assert.Single(_written);
    }

    private static RtRecord ColumnOf(RtEntity archive) => Assert.IsType<RtRecord>(Assert.Single(
        Assert.IsAssignableFrom<IEnumerable<object>>(archive.GetAttributeValueOrDefault("Columns"))));

    [Fact]
    public async Task Upsert_DeletedArchive_DoesNotComeBackActivatedWithoutATable()
    {
        var written = await UpsertSeedOf(GivenStoredArchive(RtState.Archived));

        Assert.NotEqual(RtState.Archived, written.RtState);
        Assert.Equal((int)CkArchiveStatus.Disabled, Convert.ToInt32(written.GetAttributeValueOrDefault("Status")));
        // The seed says nothing about it: the archive that comes back was never activated.
        Assert.Null(written.GetAttributeValueOrDefault("FirstActivatedAt"));
        Assert.Null(ColumnOf(written).GetAttributeValueOrDefault("ComputedVersion"));
        Assert.Null(ColumnOf(written).GetAttributeValueOrDefault("PendingFormula"));
    }

    [Fact]
    public async Task Upsert_LiveArchive_KeepsItsStatusAndTheRuntimeMembersOfItsColumns()
    {
        var written = await UpsertSeedOf(GivenStoredArchive(RtState.Active));

        Assert.Equal((int)CkArchiveStatus.Activated, Convert.ToInt32(written.GetAttributeValueOrDefault("Status")));
        Assert.Equal(ActivatedAt, written.GetAttributeValueOrDefault("FirstActivatedAt"));
        Assert.Equal(3, Convert.ToInt32(ColumnOf(written).GetAttributeValueOrDefault("ComputedVersion")));
        Assert.Equal("a - b", ColumnOf(written).GetAttributeValueOrDefault("PendingFormula"));
    }
}
