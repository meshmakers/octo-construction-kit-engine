using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.AuditTrails;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.Serialization;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;
using Meshmakers.Octo.Runtime.Engine.AuditTrails;
using Meshmakers.Octo.Runtime.Engine.Exchange;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using Microsoft.Extensions.Logging;
using Xunit;
using static Meshmakers.Octo.Runtime.Engine.Tests.Security.DefaultWriteTestModel;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Exchange;

/// <summary>
///     Abuse case 7 at the engine: a user-initiated RT import (the caller path of REST ImportRt) cannot write entities of
///     a type no enforced data policy and no <c>writeAccess</c> governs unless the caller holds a role of its writer set.
///     Enforce fails the whole file before the first write (message 178), also when the caller's roles are unknown (fail
///     closed); AuditOnly imports and publishes the would-be refusal; a writer role and the system path import as before.
/// </summary>
public class ImportRtModelCommandDefaultWriteTests : IDisposable
{
    private const string Tenant = "tenant1";
    private readonly List<string> _tempFiles = [];

    public void Dispose()
    {
        foreach (var file in _tempFiles)
        {
            File.Delete(file);
        }
    }

    private string TempFile()
    {
        var path = Path.GetTempFileName();
        _tempFiles.Add(path);
        return path;
    }

    private sealed class Harness
    {
        public Harness(RtDefaultWriteMode mode) : this(new RtDefaultWritePolicy(mode,
            RtDefaultWritePolicy.DefaultRoles, RtDefaultWritePolicy.DefaultRolesByModel))
        {
        }

        public Harness(RtDefaultWritePolicy policy)
        {
            A.CallTo(() => Repository.TenantId).Returns(Tenant);
            A.CallTo(() => Repository.GetSessionAsync()).Returns(Task.FromResult(Session));
            A.CallTo(() => Resolver.GetPolicyTableAsync(A<IRuntimeRepository>._))
                .Returns(Task.FromResult(PolicyTable()));
            A.CallTo(() => Resolver.DefaultWritePolicy).Returns(policy);
            A.CallTo(() => CkCache.IsTenantLoaded(Tenant)).Returns(true);
            A.CallTo(() => CkCache.EnsureModelIdRanges(Tenant, A<IEnumerable<CkModelIdVersionRange>>._))
                .Returns(new List<CkModelIdVersionRange>());
            Register(CkCache, Tenant);
            A.CallTo(() => Repository.CreateTransientRtEntityByRtCkIdAsync(A<RtCkId<CkTypeId>>._))
                .ReturnsLazily(call => Task.FromResult(new RtEntity(call.GetArgument<RtCkId<CkTypeId>>(0)!,
                    OctoObjectId.GenerateNewId())));
            A.CallTo(() => Repository.GetRtEntitiesByIdAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                    A<IReadOnlyList<OctoObjectId>>._, A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
                .Returns(Task.FromResult<IResultSet<RtEntity>>(new ResultSet<RtEntity>([], 0, null, null)));
            A.CallTo(() => Repository.BulkInsertRtEntitiesAsync(A<IOctoSession>._, A<IEnumerable<RtEntity>>._,
                    A<BulkOperationOptions>._))
                .Invokes(call => Written.AddRange(call.GetArgument<IEnumerable<RtEntity>>(1)!));
            A.CallTo(() => Sink.PublishAsync(A<AuditEvent>._, A<CancellationToken>._))
                .Invokes(call => Events.Add(call.GetArgument<AuditEvent>(0)!));
        }

        public IRuntimeRepository Repository { get; } = A.Fake<IRuntimeRepository>();
        public ICkCacheService CkCache { get; } = A.Fake<ICkCacheService>();
        public IDataPermissionResolver Resolver { get; } = A.Fake<IDataPermissionResolver>();
        public IRtYamlSerializer Yaml { get; } = A.Fake<IRtYamlSerializer>();
        public IRtJsonSerializer Json { get; } = A.Fake<IRtJsonSerializer>();
        public IAuditEventSink Sink { get; } = A.Fake<IAuditEventSink>();
        public IOctoSession Session { get; } = A.Fake<IOctoSession>();
        public List<RtEntity> Written { get; } = [];
        public List<AuditEvent> Events { get; } = [];
        public CapturingLogger Logger { get; } = new();

        public ImportRtModelCommand CreateCommand() =>
            new(Logger, CkCache, Yaml, Json, A.Fake<IRtImportAuditTrail>(), new RtImportOptions(), Resolver, Sink);

        public void YamlReturns(params RtEntityTcDto[] entities)
        {
            var root = new RtModelRootTcDto { Entities = entities.ToList() };
            A.CallTo(() => Yaml.DeserializeAsync(A<Stream>._, A<string>._, A<OperationResult>._))
                .Returns(Task.FromResult(root));
        }

        public void JsonReturnsBulks(params RtEntityTcDto[][] bulks)
        {
            A.CallTo(() => Json.DeserializeStreamAsync(A<Stream>._, A<CancellationToken?>._))
                .ReturnsLazily(() => Task.FromResult<IRtDeserializeStream>(new FakeRtDeserializeStream(bulks)));
        }
    }

    private sealed class CapturingLogger : ILogger<ImportRtModelCommand>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    private static RtEntityTcDto Dto(string ckType) =>
        new() { RtId = OctoObjectId.GenerateNewId(), CkTypeId = Rt(ckType) };

    private static RtImportCallerContext Caller(params string[] roles) =>
        RtImportCallerContext.UserInitiated("caller-1", RtPrincipalKind.Client, roles);

    [Fact]
    public async Task Enforce_RoleLessCaller_Yaml_IsRefusedWith178_AndWritesNothing()
    {
        var h = new Harness(RtDefaultWriteMode.Enforce);
        h.YamlReturns(Dto(AdapterType), Dto(NotificationType));

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert, Caller()));

        Assert.Equal(178, ex.MessageNumber);
        Assert.Equal(2, ex.Messages.Count);
        Assert.Empty(h.Written);
        A.CallTo(() => h.Session.CommitTransactionAsync()).MustNotHaveHappened();
    }

    [Fact]
    public async Task Enforce_UnknownRoles_AreJudgedAsNone_FailClosed()
    {
        var h = new Harness(RtDefaultWriteMode.Enforce);
        h.YamlReturns(Dto(DashboardType));

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert,
            RtImportCallerContext.UserInitiated("caller-1", RtPrincipalKind.Client)));

        Assert.Equal(178, ex.MessageNumber);
        Assert.Empty(h.Written);
    }

    [Fact]
    public async Task Enforce_RoleLessCaller_JsonBulks_IsRefusedBeforeTheFirstBulk()
    {
        var h = new Harness(RtDefaultWriteMode.Enforce);
        h.JsonReturnsBulks([Dto(AdapterType)], [Dto(BotJobType)]);

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(h.Repository,
            TempFile(), "application/json", ImportStrategy.Upsert, Caller("Reader")));

        Assert.Equal(178, ex.MessageNumber);
        Assert.Equal(2, ex.Messages.Count);
        Assert.Empty(h.Written);
    }

    [Fact]
    public async Task Enforce_WriterRole_Imports()
    {
        var h = new Harness(RtDefaultWriteMode.Enforce);
        h.YamlReturns(Dto(AdapterType), Dto(DashboardType));

        await h.CreateCommand().ImportAsCallerAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, Caller("DataModelManagement"));

        Assert.Equal(2, h.Written.Count);
    }

    [Fact]
    public async Task AuditOnly_RoleLessCaller_Imports_AndPublishesTheRtImportPath()
    {
        var h = new Harness(RtDefaultWriteMode.AuditOnly);
        h.YamlReturns(Dto(AdapterType));

        await h.CreateCommand().ImportAsCallerAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, Caller());

        Assert.Single(h.Written);
        var auditEvent = Assert.Single(h.Events,
            e => e.Category == DataPermissionAudit.DefaultWriteViolationCategory);
        Assert.Equal("rt import", auditEvent.Metadata!["Path"]);
        Assert.Equal("none", auditEvent.Metadata["Roles"]);
    }

    [Fact]
    public async Task Enforce_BlueprintSeedAndInstallPath_WithoutCaller_KeepsImporting()
    {
        var h = new Harness(RtDefaultWriteMode.Enforce);
        h.YamlReturns(Dto(AdapterType));

        await h.CreateCommand().ImportAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert);

        Assert.Single(h.Written);
    }

    private static RtDefaultWritePolicy TypeSetsEnforced() => new(RtDefaultWriteMode.Enforce,
        RtDefaultWritePolicy.DefaultRoles, RtDefaultWritePolicy.DefaultRolesByModel,
        RtDefaultWritePolicy.DefaultRolesByType, RtDefaultWriteMode.Enforce);

    private static RtEntityTcDto PipelineUsing(string configurationType)
    {
        var pipeline = Dto(PipelineType);
        pipeline.Associations =
        [
            new RtAssociationTcDto
            {
                RoleId = "System.Communication/Uses", TargetRtId = OctoObjectId.GenerateNewId(),
                TargetCkTypeId = Rt(configurationType)
            }
        ];
        return pipeline;
    }

    public static TheoryData<string, bool> TokenDecidingTypesAndFormats()
    {
        var data = new TheoryData<string, bool>();
        foreach (var type in new[] { CommunicationAiConfigurationType, McpConfigurationType, ServiceAccountType })
        {
            data.Add(type, true);
            data.Add(type, false);
        }

        return data;
    }

    private static async Task<ExchangeException> ImportAsPipelineEditorAsync(Harness harness, bool asYaml,
        RtEntityTcDto entity, string filePath)
    {
        if (asYaml)
        {
            harness.YamlReturns(entity);
        }
        else
        {
            harness.JsonReturnsBulks([entity]);
        }

        var mimeType = asYaml ? ExchangeMimeTypes.MimeTypeYaml : "application/json";
        return await Assert.ThrowsAsync<ExchangeException>(() => harness.CreateCommand().ImportAsCallerAsync(
            harness.Repository, filePath, mimeType, ImportStrategy.Upsert, Caller("Development")));
    }

    private static void AssertRefusedOn(ExchangeException refusal, string type, Harness harness)
    {
        Assert.Equal(179, refusal.MessageNumber);
        Assert.Equal(type, Assert.Single(refusal.Messages).Parameters["ckTypeId"]);
        Assert.Empty(harness.Written);
    }

    [Theory]
    [MemberData(nameof(TokenDecidingTypesAndFormats))]
    public async Task OffPolicy_PipelineEditorImportOfATokenDecidingConfiguration_IsRefused(string type, bool asYaml)
    {
        var h = new Harness(RtDefaultWritePolicy.Off);

        var refusal = await ImportAsPipelineEditorAsync(h, asYaml, Dto(type), TempFile());

        AssertRefusedOn(refusal, type, h);
    }

    [Theory]
    [MemberData(nameof(TokenDecidingTypesAndFormats))]
    public async Task OffPolicy_PipelineEditorImportOfAnEdgeToATokenDecidingConfiguration_IsRefused(string type,
        bool asYaml)
    {
        var h = new Harness(RtDefaultWritePolicy.Off);

        var refusal = await ImportAsPipelineEditorAsync(h, asYaml, PipelineUsing(type), TempFile());

        AssertRefusedOn(refusal, type, h);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OffPolicy_TenantTypeListWithoutTheConfigurationType_StillRefusesThePipelineEditor(bool asYaml)
    {
        var h = new Harness(RtDefaultWritePolicy.Off);
        A.CallTo(() => h.CkCache.GetCkTypes(Tenant)).Returns([]);

        var refusal = await ImportAsPipelineEditorAsync(h, asYaml, Dto(CommunicationAiConfigurationType), TempFile());

        AssertRefusedOn(refusal, CommunicationAiConfigurationType, h);
    }

    // Replacement writer sets, abuse case 2: a DataModelManagement caller imports a workload through ImportRt.
    [Fact]
    public async Task TypeSetEnforce_DataModelManagementImportOfAnApplication_IsRefusedWith179_AndWritesNothing()
    {
        var h = new Harness(TypeSetsEnforced());
        h.YamlReturns(Dto(NotificationType), Dto(ApplicationType));

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert, Caller("DataModelManagement")));

        Assert.Equal(179, ex.MessageNumber);
        var message = Assert.Single(ex.Messages);
        Assert.Equal(ApplicationType, message.Parameters["ckTypeId"]);
        Assert.Empty(h.Written);
    }

    [Fact]
    public async Task TypeSetEnforce_CommunicationManagementImportOfAnApplication_Writes()
    {
        var h = new Harness(TypeSetsEnforced());
        h.YamlReturns(Dto(ApplicationType));

        await h.CreateCommand().ImportAsCallerAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, Caller("CommunicationManagement"));

        Assert.Single(h.Written);
    }

    // The refusal is logged on the rt import path too. A caller context without a client id (an older producer or queued
    // job) names the client 'none', never the subject itself (which may be a user's sub).
    [Fact]
    public async Task Enforce_RefusedImport_LogsTheRefusal_WithoutTheSubject()
    {
        var h = new Harness(TypeSetsEnforced());
        h.YamlReturns(Dto(ApplicationType));

        await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert,
            RtImportCallerContext.UserInitiated("user-sub-4711", RtPrincipalKind.Interactive, ["DataModelManagement"])));

        var line = Assert.Single(h.Logger.Warnings, w => w.StartsWith("Default writer rule (Enforce, refused)"));
        Assert.Contains("client 'none'", line);
        Assert.Contains(ApplicationType, line);
        Assert.Contains("through the rt import", line);
        Assert.All(h.Logger.Warnings, w => Assert.DoesNotContain("user-sub-4711", w));
    }

    [Fact]
    public async Task AuditOnly_Import_LogsTheSurveyLine_WithoutTheSubject()
    {
        var h = new Harness(RtDefaultWriteMode.AuditOnly);
        h.YamlReturns(Dto(AdapterType));

        await h.CreateCommand().ImportAsCallerAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, Caller());

        var line = Assert.Single(h.Logger.Warnings, w => w.StartsWith("Default writer rule (AuditOnly, not blocked)"));
        Assert.Contains("through the rt import", line);
        Assert.All(h.Logger.Warnings, w => Assert.DoesNotContain("caller-1", w));
    }

    // The producer passes the token's client id; the import's lines name it, never the subject.
    [Fact]
    public async Task Enforce_RefusedImport_NamesTheClientIdTheProducerPassed_NeverTheSubject()
    {
        var h = new Harness(TypeSetsEnforced());
        h.YamlReturns(Dto(ApplicationType));

        await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert,
            RtImportCallerContext.UserInitiated("user-sub-4711", RtPrincipalKind.Client, ["DataModelManagement"])
                .WithClientId("ci-deploy")));

        var line = Assert.Single(h.Logger.Warnings, w => w.StartsWith("Default writer rule (Enforce, refused)"));
        Assert.Contains("client 'ci-deploy'", line);
        Assert.All(h.Logger.Warnings, w => Assert.DoesNotContain("user-sub-4711", w));
    }

    // Abuse case: a forged client id (line break, quote) never reaches the import's line.
    [Fact]
    public async Task Enforce_RefusedImport_ForgedClientId_IsDropped_AndNamedNone()
    {
        var h = new Harness(TypeSetsEnforced());
        h.YamlReturns(Dto(ApplicationType));

        await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert,
            RtImportCallerContext.UserInitiated("user-sub-4711", RtPrincipalKind.Client, ["DataModelManagement"])
                .WithClientId("evil'\nDefault writer rule (AuditOnly, not blocked): client 'admin")));

        var line = Assert.Single(h.Logger.Warnings, w => w.StartsWith("Default writer rule (Enforce, refused)"));
        Assert.Contains("client 'none'", line);
        Assert.DoesNotContain("evil", line);
    }
}
