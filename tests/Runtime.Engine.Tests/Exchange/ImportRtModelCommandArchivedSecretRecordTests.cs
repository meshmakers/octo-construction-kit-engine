using FakeItEasy;

using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.AuditTrails;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.Serialization;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;
using Meshmakers.Octo.Runtime.Engine.Exchange;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using Meshmakers.Octo.Runtime.Engine.Tests.Secrets;

using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Exchange;

/// <summary>
///     The upsert writes over an archived seed entity as well (and makes it active). Through the whole import,
///     the stored secret of a record member must survive like on any stored entity; before, the preserve pass read
///     without archived entities, treated the entity as new and the empty seed value replaced the secret.
/// </summary>
public class ImportRtModelCommandArchivedSecretRecordTests
{
    private readonly SecretTestModel _model = new();
    private readonly IRuntimeRepository _repository = A.Fake<IRuntimeRepository>();
    private readonly List<RtEntity> _written = [];

    public ImportRtModelCommandArchivedSecretRecordTests()
    {
        A.CallTo(() => _repository.TenantId).Returns(SecretTestModel.TenantId);
        A.CallTo(() => _repository.GetSessionAsync()).Returns(Task.FromResult(A.Fake<IOctoSession>()));
        A.CallTo(() => _model.Cache.EnsureModelIdRanges(SecretTestModel.TenantId,
                A<IEnumerable<CkModelIdVersionRange>>._))
            .Returns(new List<CkModelIdVersionRange>());
        A.CallTo(() => _repository.CreateTransientRtEntityByRtCkIdAsync(A<RtCkId<CkTypeId>>._))
            .ReturnsLazily(call => Task.FromResult(new RtEntity(call.GetArgument<RtCkId<CkTypeId>>(0)!,
                OctoObjectId.GenerateNewId())));
        A.CallTo(() => _repository.BulkInsertRtEntitiesAsync(A<IOctoSession>._, A<IEnumerable<RtEntity>>._,
                A<BulkOperationOptions>._))
            .Invokes(call => _written.AddRange(call.GetArgument<IEnumerable<RtEntity>>(1)!));
    }

    private RtCkId<CkAttributeId> AttrId(CkTypeWithAttributesGraph graph, string name) =>
        graph.AllAttributesByName[name].CkAttributeId.ToRtCkId();

    private RtRecordTcDto CredentialDto(string key, object? value)
    {
        var dto = new RtRecordTcDto { CkRecordId = _model.Credential.CkRecordId.ToRtCkId() };
        dto.Attributes.Add(new RtAttributeTcDto { Id = AttrId(_model.Credential, "Key"), Value = key });
        dto.Attributes.Add(new RtAttributeTcDto { Id = AttrId(_model.Credential, "Value"), Value = value });
        return dto;
    }

    /// <summary>Like the repository: an archived entity is returned only when the read includes archived ones.</summary>
    private void Stored(RtEntity entity)
    {
        A.CallTo(() => _repository.GetRtEntitiesByIdAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                A<IReadOnlyList<OctoObjectId>>._, A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
            .ReturnsLazily(call =>
            {
                var includeArchived = call.GetArgument<RtEntityQueryOptions>(3)?.GlobalFilter?.IncludeArchived ?? false;
                List<RtEntity> visible = includeArchived || entity.RtState != RtState.Archived ? [entity] : [];
                return Task.FromResult<IResultSet<RtEntity>>(new ResultSet<RtEntity>(visible, visible.Count, null, null));
            });
    }

    [Theory]
    [InlineData(AttributeOwnershipDto.SeedOwned)]
    // A runtime state list comes from the import, but the secret of an element with the same key is still kept.
    [InlineData(AttributeOwnershipDto.RuntimeState)]
    public async Task Upsert_ArchivedEntity_KeepsTheStoredSecretOfARecordMember(AttributeOwnershipDto ownership)
    {
        _model.Config.AllAttributesByName["Credentials"].Ownership = ownership;
        var storedSecret = SecretTestModel.CreateProtector().Protect("stored-secret");
        var existing = _model.NewConfig();
        existing.RtState = RtState.Archived;
        existing.SetAttributeRawValue("Name", "old");
        existing.SetAttributeRawValue("ApiKey", storedSecret);
        existing.SetAttributeRawValue("Credentials", new List<RtRecord> { _model.CredentialRecord("a", storedSecret) });
        Stored(existing);
        var seed = new RtEntityTcDto { RtId = existing.RtId, CkTypeId = existing.CkTypeId! };
        seed.Attributes.Add(new RtAttributeTcDto { Id = AttrId(_model.Config, "Name"), Value = "seed" });
        seed.Attributes.Add(new RtAttributeTcDto
        {
            Id = AttrId(_model.Config, "Credentials"), Value = new List<object> { CredentialDto("a", "") }
        });
        var command = new ImportRtModelCommand(NullLogger<ImportRtModelCommand>.Instance, _model.Cache,
            A.Fake<IRtYamlSerializer>(), A.Fake<IRtJsonSerializer>(), A.Fake<IRtImportAuditTrail>(),
            new RtImportOptions(), A.Fake<IDataPermissionResolver>(), A.Fake<IAuditEventSink>());

        await command.ImportModelAsync(_repository, new RtModelRootTcDto { Entities = [seed] }, ImportStrategy.Upsert);

        var written = Assert.Single(_written);
        Assert.Equal("seed", written.GetAttributeStringValueOrDefault("Name"));
        var credentials = Assert.IsAssignableFrom<IEnumerable<object>>(written.GetAttributeValueOrDefault("Credentials"));
        var credential = Assert.IsType<RtRecord>(Assert.Single(credentials));
        Assert.Equal(storedSecret, credential.GetAttributeValueOrDefault("Value"));
    }
}
