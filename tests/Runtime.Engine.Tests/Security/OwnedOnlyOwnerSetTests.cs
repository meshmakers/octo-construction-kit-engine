using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.Security;
using Meshmakers.Octo.Runtime.Engine.Tests.Secrets;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Security;

/// <summary>
///     A multi-valued owner attribute (an <c>ownerAttributePath</c> ending in a StringArray) is an owner set;
///     every element owns the record. One test per abuse case of the invariant (work item comment), on the real write
///     funnel (data-permission guard, BulkRtMutation, entity rule engine) over an in-memory collection and on the public
///     permission evaluator the CK method gateway uses: each owner sees and writes the record, nobody else with an
///     owner-scoped grant does; an owner-scoped writer can neither plant a record with other owners nor edit the owner
///     list; a full-scope grant and a system session (the CK method handler that maintains the list) can.
/// </summary>
public class OwnedOnlyOwnerSetTests : HiddenOrMissingWriteFixture
{
    private const string OwnedRole = "Therapist";
    private const string FullRole = "FrontDesk";
    private const string PatientType = "Test/Patient";
    private const string OwnersAttribute = "OwnerUserIds";

    private const string T1 = "therapist-1";
    private const string T2 = "therapist-2";
    private const string T3 = "therapist-3";

    private const string CaredPatientType = "Test/CaredPatient";
    private const string BrokenPatientType = "Test/BrokenPatient";
    private const string NestedOwnerPath = "Care.TherapistIds";

    private readonly RtCkId<CkTypeId> _patientTypeId;
    private readonly RtCkId<CkTypeId> _caredPatientTypeId;
    private readonly RtCkId<CkTypeId> _brokenPatientTypeId;
    private readonly RtCkId<CkRecordId> _careRecordId;

    public OwnedOnlyOwnerSetTests()
    {
        var patientGraph = new CkTypeGraph(new CkId<CkTypeId>("Test-1.0.0/Patient"), false, false, true, [], null,
            null, [], [],
            new[]
            {
                SecretTestModel.Attr("Name", AttributeValueTypesDto.String),
                SecretTestModel.Attr(OwnersAttribute, AttributeValueTypesDto.StringArray)
            }.ToDictionary(a => a.CkAttributeId, a => a), [], new CkGraphDirectedAssociations([]), "Patient", false,
            ownerAttributePath: OwnersAttribute);
        RegisterGraph(patientGraph);
        _patientTypeId = patientGraph.CkTypeId.ToRtCkId();

        // A nested owner set: the owner path walks the single-valued record Care to its StringArray TherapistIds.
        var careRecord = new CkRecordGraph(new CkId<CkRecordId>("Test-1.0.0/Care"), false, false, [], null, [], [],
            new[] { SecretTestModel.Attr("TherapistIds", AttributeValueTypesDto.StringArray) }
                .ToDictionary(a => a.CkAttributeId, a => a), "Care");
        RegisterRecord(careRecord);
        _careRecordId = careRecord.CkRecordId.ToRtCkId();
        var caredGraph = PatientGraphWithCare("CaredPatient", careRecord.CkRecordId);
        RegisterGraph(caredGraph);
        _caredPatientTypeId = caredGraph.CkTypeId.ToRtCkId();

        // The same declared path whose record the CK cache does not know: the terminal cannot be resolved.
        var brokenGraph = PatientGraphWithCare("BrokenPatient", new CkId<CkRecordId>("Test-1.0.0/UnknownCare"));
        RegisterGraph(brokenGraph);
        _brokenPatientTypeId = brokenGraph.CkTypeId.ToRtCkId();
    }

    private static CkTypeGraph PatientGraphWithCare(string name, CkId<CkRecordId> careRecordId) =>
        new(new CkId<CkTypeId>($"Test-1.0.0/{name}"), false, false, true, [], null, null, [], [],
            new[]
            {
                SecretTestModel.Attr("Name", AttributeValueTypesDto.String),
                SecretTestModel.Attr("Care", AttributeValueTypesDto.Record, recordId: careRecordId)
            }.ToDictionary(a => a.CkAttributeId, a => a), [], new CkGraphDirectedAssociations([]), name, false,
            ownerAttributePath: NestedOwnerPath);

    private void RegisterRecord(CkRecordGraph record)
    {
        CkRecordGraph? ignored;
        var rtId = record.CkRecordId.ToRtCkId();
        A.CallTo(() => Model.Cache.TryGetRtCkRecord(SecretTestModel.TenantId,
                A<RtCkId<CkRecordId>>.That.Matches(id => id != null && id.FullName == rtId.FullName), out ignored))
            .Returns(true).AssignsOutAndRefParameters(record);
        A.CallTo(() => Model.Cache.TryGetCkRecord(SecretTestModel.TenantId,
                A<CkId<CkRecordId>>.That.Matches(id => id != null && id.FullName == record.CkRecordId.FullName),
                out ignored))
            .Returns(true).AssignsOutAndRefParameters(record);
        A.CallTo(() => Model.Cache.GetRtCkRecord(SecretTestModel.TenantId,
                A<RtCkId<CkRecordId>>.That.Matches(id => id != null && id.FullName == rtId.FullName)))
            .Returns(record);
    }

    private static RtDataPolicyTable Policies() =>
        new(
        [
            // A clinic: therapists read and write the patients they treat, the front desk reads and writes all.
            new RtDataPolicyRule("owned", new HashSet<string> { PatientType, CaredPatientType, BrokenPatientType },
                [RtDataAction.Read, RtDataAction.Write, RtDataAction.Delete], true, false,
                new HashSet<string> { OwnedRole }),
            new RtDataPolicyRule("full", new HashSet<string> { PatientType, CaredPatientType, BrokenPatientType },
                [RtDataAction.Read, RtDataAction.Write, RtDataAction.Delete], false, false,
                new HashSet<string> { FullRole })
        ]);

    private static IOctoSession Therapist(string subject, params string[] extraRoles)
    {
        var session = A.Fake<IOctoSecureSession>();
        A.CallTo(() => session.SecurityContext)
            .Returns(RtSecurityContext.ForUser(subject, [OwnedRole, .. extraRoles]));
        return session;
    }

    // ---- Abuse case 1: each owner reaches the record, nobody else with an owner-scoped grant ----

    [Fact]
    public async Task CoOwner_UpdatesTheRecord_TheOtherTherapistGetsNotFound()
    {
        var stored = StorePatient(T1, T2);

        await ApplyAsync(Repository(Policies()), Therapist(T2), [Update(NameOnly(stored.RtId, "by co-owner"))]);
        Assert.NotEmpty(Writes());

        Fake.ClearRecordedCalls(Collection);
        var answer = await AnswerOfAsync(() => ApplyAsync(Repository(Policies()), Therapist(T3),
            [Update(NameOnly(stored.RtId, "by stranger"))]), stored.RtId);
        AssertNotFound(answer);
        AssertNothingWritten();
    }

    [Theory]
    [InlineData(T1, true)]
    [InlineData(T2, true)]
    [InlineData(T3, false)]
    public void IsOwnedBy_IsMembershipInTheStoredOwnerSet(string subject, bool expected)
    {
        var stored = StorePatient(T1, T2);

        Assert.Equal(expected, DataPermissionRules.IsOwnedBy(stored, Model.Cache, SecretTestModel.TenantId,
            OwnersAttribute, RtSecurityContext.ForUser(subject, [OwnedRole])));
    }

    [Fact]
    public void IsOwnedBy_EmptyOwnerSet_OrAListWithANonStringElement_IsOwnedByNobody()
    {
        var empty = StorePatient();
        var mixed = Patient(OctoObjectId.GenerateNewId(), new List<object?> { T1, null });
        var numbers = Patient(OctoObjectId.GenerateNewId(), new List<object?> { 1, 2 });

        foreach (var entity in new[] { empty, mixed, numbers })
        {
            Assert.False(DataPermissionRules.IsOwnedBy(entity, Model.Cache, SecretTestModel.TenantId, OwnersAttribute,
                RtSecurityContext.ForUser(T1, [OwnedRole])));
        }
    }

    [Fact]
    public void ToOwnerSet_AcceptsTheStoredListShapes_AndRefusesOthers()
    {
        Assert.Equal(new[] { T1, T2 }, RtDataOwnership.ToOwnerSet(new[] { T1, T2, T1 })!.Order());
        Assert.Equal(new[] { T1 }, RtDataOwnership.ToOwnerSet(new List<object> { T1 })!.ToArray());
        Assert.Equal(new[] { T1 }, RtDataOwnership.ToOwnerSet(T1)!.ToArray());
        Assert.Empty(RtDataOwnership.ToOwnerSet(new List<string>())!);
        Assert.Null(RtDataOwnership.ToOwnerSet(null));
        Assert.Null(RtDataOwnership.ToOwnerSet(42));
        Assert.Null(RtDataOwnership.ToOwnerSet(new List<object?> { T1, 7 }));
    }

    // ---- Abuse case 2: a full-scope role sees and changes all; most permissive grant wins ----

    [Fact]
    public async Task FullScopeRole_ChangesTheOwnerList()
    {
        var stored = StorePatient(T1, T2);

        await ApplyAsync(Repository(Policies()), UserSession(FullRole),
        [
            Update(Patient(stored.RtId, new List<string> { T1, T3 })),
            EntityUpdateInfo<RtEntity>.CreateInsert(Patient(OctoObjectId.GenerateNewId(), new List<string> { T2, T3 }))
        ]);

        Assert.NotEmpty(Writes());
    }

    [Fact]
    public async Task OwnerScopedAndFullScopeRole_TogetherMayWriteAnyRecord()
    {
        var stored = StorePatient(T2);

        await ApplyAsync(Repository(Policies()), Therapist(T1, FullRole),
            [Update(Patient(stored.RtId, new List<string> { T1, T2 }))]);

        Assert.NotEmpty(Writes());
    }

    // ---- Abuse case 3: direct write, insert with other owners ----

    [Theory]
    [InlineData(T2)]
    [InlineData(T1, T2)]
    public async Task Insert_ListingAnotherOwner_IsRefusedAndNothingIsWritten(params string[] owners)
    {
        var answer = await AnswerOfAsync(() => ApplyAsync(Repository(Policies()), Therapist(T1),
            [EntityUpdateInfo<RtEntity>.CreateInsert(Patient(OctoObjectId.GenerateNewId(), owners.ToList()))]), default);

        AssertOwnerValueRefused(answer);
        AssertNothingWritten();
    }

    [Fact]
    public async Task Insert_WithoutOwnerList_OrWithASingleStringInsteadOfAList_IsRefused()
    {
        foreach (var owners in new object?[] { null, T1 })
        {
            Fake.ClearRecordedCalls(Collection);
            var answer = await AnswerOfAsync(() => ApplyAsync(Repository(Policies()), Therapist(T1),
                [EntityUpdateInfo<RtEntity>.CreateInsert(Patient(OctoObjectId.GenerateNewId(), owners))]), default);

            AssertOwnerValueRefused(answer);
            AssertNothingWritten();
        }
    }

    [Fact]
    public async Task Insert_ListingOnlyTheCaller_IsWritten()
    {
        await ApplyAsync(Repository(Policies()), Therapist(T1),
            [EntityUpdateInfo<RtEntity>.CreateInsert(Patient(OctoObjectId.GenerateNewId(), new List<string> { T1 }))]);

        Assert.NotEmpty(Writes());
    }

    // ---- Abuse case 4: direct write, editing the owner list ----

    [Theory]
    [InlineData(T1, T2, T3)] // adds a third therapist
    [InlineData(T1)] // removes the co-owner
    [InlineData(T1, T3)] // swaps the co-owner
    public async Task Update_OfOwnRecord_ChangingTheOwnerList_IsRefusedAndTheRecordIsUnchanged(params string[] owners)
    {
        var stored = StorePatient(T1, T2);

        var answer = await AnswerOfAsync(() => ApplyAsync(Repository(Policies()), Therapist(T1),
            [Update(Patient(stored.RtId, owners.ToList()))]), stored.RtId);

        AssertOwnerValueRefused(answer);
        AssertNothingWritten();
        Assert.Equal(new[] { T1, T2 }, ((IEnumerable<string>)StoredEntities[stored.RtId].Attributes[OwnersAttribute]!));
    }

    [Fact]
    public async Task Update_OfOwnRecord_KeepingTheOwnerListInAnotherOrder_IsWritten()
    {
        var stored = StorePatient(T1, T2);

        await ApplyAsync(Repository(Policies()), Therapist(T1),
            [Update(Patient(stored.RtId, new List<string> { T2, T1, T2 }))]);

        Assert.NotEmpty(Writes());
    }

    [Fact]
    public async Task Replace_OfOwnRecord_DroppingTheOwnerList_IsRefused()
    {
        var stored = StorePatient(T1, T2);
        var payload = Patient(stored.RtId, null);

        var answer = await AnswerOfAsync(() => ApplyAsync(Repository(Policies()), Therapist(T1),
            [EntityUpdateInfo<RtEntity>.CreateReplace(new RtEntityId(_patientTypeId, stored.RtId), payload)]),
            stored.RtId);

        AssertOwnerValueRefused(answer);
        AssertNothingWritten();
    }

    [Fact]
    public async Task Update_OfAnotherTherapistsRecord_KeepingItsList_IsNotFound()
    {
        // The stored list is kept, but the caller is not in it: the visibility check hides the record.
        var stored = StorePatient(T2);

        var answer = await AnswerOfAsync(() => ApplyAsync(Repository(Policies()), Therapist(T1),
            [Update(Patient(stored.RtId, new List<string> { T2 }))]), stored.RtId);

        AssertNotFound(answer);
        AssertNothingWritten();
    }

    // ---- Abuse case 6: CK method path - the gateway's evaluator after loading the target ----

    [Theory]
    [InlineData(T2, RtDataPermissionDecision.Allowed)]
    [InlineData(T3, RtDataPermissionDecision.NotVisible)]
    public async Task Evaluator_MethodTargetCheck_FollowsTheOwnerSet(string subject,
        RtDataPermissionDecision expected)
    {
        var stored = StorePatient(T1, T2);
        var evaluator = Evaluator(out var repository);

        var verdict = await evaluator.EvaluateAsync(repository, RtSecurityContext.ForUser(subject, [OwnedRole]),
            new RtEntityId(_patientTypeId, stored.RtId), RtDataAction.Write, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(expected, verdict.Decision);
    }

    [Fact]
    public async Task Evaluator_FullScopeRole_IsAllowedOnARecordItDoesNotOwn()
    {
        var stored = StorePatient(T1, T2);
        var evaluator = Evaluator(out var repository);

        var verdict = await evaluator.EvaluateAsync(repository, RtSecurityContext.ForUser("desk", [FullRole]),
            new RtEntityId(_patientTypeId, stored.RtId), RtDataAction.Write, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(RtDataPermissionDecision.Allowed, verdict.Decision);
    }

    // ---- Abuse case 8: the owner list is maintained by the CK method (system session), never by the caller ----

    [Fact]
    public async Task MaintenanceHandler_OnASystemSession_RewritesTheOwnerList()
    {
        // The method-side pattern: the handler recomputes the list from server-side data (the associations) and
        // writes it with service rights. The caller cannot do the same write (abuse case 4).
        var stored = StorePatient(T1, T2);

        await ApplyAsync(Repository(Policies()), SystemSession(),
            [Update(Patient(stored.RtId, new List<string> { T1, T3 }))]);

        Assert.NotEmpty(Writes());
    }

    [Fact]
    public async Task CallerContextSession_WithADeclaredWriteChannel_ChangingTheOwnerList_IsRefused()
    {
        // A handler that writes with the caller's context (declared channel) stays bound to the owner-set rule.
        var stored = StorePatient(T1, T2);
        var session = A.Fake<IOctoSecureSession>();
        A.CallTo(() => session.SecurityContext).Returns(RtSecurityContext.ForUser(T1, [OwnedRole])
            .WithWriteChannel("Test/OwnerMaintenance"));

        var answer = await AnswerOfAsync(() => ApplyAsync(Repository(Policies()), session,
            [Update(Patient(stored.RtId, new List<string> { T1, T3 }))]), stored.RtId);

        AssertOwnerValueRefused(answer);
        AssertNothingWritten();
    }

    // ---- The rule itself ----

    [Fact]
    public void IncomingOwnerSetIsAllowed_WithoutAStoredSet_RequiresExactlyTheCaller()
    {
        var caller = RtSecurityContext.ForUser(T1, [OwnedRole]);
        var payload = Patient(OctoObjectId.GenerateNewId(), new List<string> { T1 });
        var foreign = Patient(OctoObjectId.GenerateNewId(), new List<string> { T1, T2 });

        Assert.True(DataPermissionRules.IncomingOwnerSetIsAllowed(EntityModOptions.Replace, payload, OwnersAttribute,
            null, caller));
        Assert.False(DataPermissionRules.IncomingOwnerSetIsAllowed(EntityModOptions.Replace, foreign, OwnersAttribute,
            null, caller));
        Assert.False(DataPermissionRules.IncomingOwnerSetIsAllowed(EntityModOptions.Insert, payload, OwnersAttribute,
            null, RtSecurityContext.ForUser(null, [OwnedRole])));
    }

    [Fact]
    public void GetOwnerAttributeKind_FollowsTheDeclaredTerminal()
    {
        Assert.Equal(RtOwnerAttributeKind.Set, Kind(_patientTypeId));
        Assert.Equal(RtOwnerAttributeKind.Set, Kind(_caredPatientTypeId));
        Assert.Equal(RtOwnerAttributeKind.Unresolved, Kind(_brokenPatientTypeId));
        Assert.Equal(RtOwnerAttributeKind.CreatedBy, Kind(new RtCkId<CkTypeId>("Test/Unknown")));
        Assert.Equal(RtOwnerAttributeKind.Single, RtDataPermissionCkTypeHelper.GetOwnerAttributeKind(Model.Cache,
            SecretTestModel.TenantId, Model.Config, "Name"));
        Assert.Equal(RtOwnerAttributeKind.Unresolved, RtDataPermissionCkTypeHelper.GetOwnerAttributeKind(Model.Cache,
            SecretTestModel.TenantId, Model.Config, "Settings.Timeout"));
    }

    // ---- Shape: the declared value type decides, a value of the other shape is no owner ----

    [Fact]
    public void IsOwnedBy_ASingleStringStoredUnderAStringArrayOwner_IsOwnedByNobody()
    {
        var stored = Patient(OctoObjectId.GenerateNewId(), T1);

        Assert.False(DataPermissionRules.IsOwnedBy(stored, Model.Cache, SecretTestModel.TenantId, OwnersAttribute,
            RtSecurityContext.ForUser(T1, [OwnedRole])));
    }

    [Fact]
    public void IsOwnedBy_AListStoredUnderAStringOwner_IsOwnedByNobody()
    {
        var single = new CkTypeGraph(new CkId<CkTypeId>("Test-1.0.0/Ticket"), false, false, true, [], null, null,
            [], [],
            new[] { SecretTestModel.Attr("AssigneeId", AttributeValueTypesDto.String) }
                .ToDictionary(a => a.CkAttributeId, a => a), [], new CkGraphDirectedAssociations([]), "Ticket", false,
            ownerAttributePath: "AssigneeId");
        RegisterGraph(single);
        var ticket = new RtEntity(single.CkTypeId.ToRtCkId(), OctoObjectId.GenerateNewId());
        ticket.SetAttributeRawValue("AssigneeId", new List<string> { T1 });
        var assigned = new RtEntity(single.CkTypeId.ToRtCkId(), OctoObjectId.GenerateNewId());
        assigned.SetAttributeRawValue("AssigneeId", T1);
        var caller = RtSecurityContext.ForUser(T1, [OwnedRole]);

        Assert.False(DataPermissionRules.IsOwnedBy(ticket, Model.Cache, SecretTestModel.TenantId, "AssigneeId",
            caller));
        Assert.True(DataPermissionRules.IsOwnedBy(assigned, Model.Cache, SecretTestModel.TenantId, "AssigneeId",
            caller));
    }

    // ---- A nested owner set (Care.TherapistIds) ----

    [Theory]
    [InlineData(T1, true)]
    [InlineData(T2, true)]
    [InlineData(T3, false)]
    public void NestedOwnerSet_IsOwnedBy_IsMembershipInTheStoredList(string subject, bool expected)
    {
        var stored = CaredPatient(_caredPatientTypeId, new List<string> { T1, T2 });

        Assert.Equal(expected, DataPermissionRules.IsOwnedBy(stored, Model.Cache, SecretTestModel.TenantId,
            NestedOwnerPath, RtSecurityContext.ForUser(subject, [OwnedRole])));
    }

    [Fact]
    public async Task NestedOwnerSet_InsertListingAnotherOwner_OrASingleString_IsRefused()
    {
        foreach (var owners in new object?[] { new List<string> { T1, T2 }, T1, null })
        {
            Fake.ClearRecordedCalls(Collection);
            var answer = await AnswerOfAsync(() => ApplyAsync(Repository(Policies()), Therapist(T1),
                [EntityUpdateInfo<RtEntity>.CreateInsert(CaredPatient(_caredPatientTypeId, owners))]), default);

            AssertOwnerValueRefused(answer);
            AssertNothingWritten();
        }
    }

    [Fact]
    public async Task NestedOwnerSet_InsertListingOnlyTheCaller_IsWritten()
    {
        await ApplyAsync(Repository(Policies()), Therapist(T1),
            [EntityUpdateInfo<RtEntity>.CreateInsert(CaredPatient(_caredPatientTypeId, new List<string> { T1 }))]);

        Assert.NotEmpty(Writes());
    }

    [Fact]
    public async Task NestedOwnerSet_UpdateReplacingTheListWithASingleString_IsRefusedAndTheRecordIsUnchanged()
    {
        var stored = CaredPatient(_caredPatientTypeId, new List<string> { T1, T2 });
        stored.RtCreatedBy = "front-desk";
        StoredEntities[stored.RtId] = stored;

        var answer = await AnswerOfAsync(() => ApplyAsync(Repository(Policies()), Therapist(T1),
            [Update(CaredPatient(_caredPatientTypeId, T1, stored.RtId))]), stored.RtId);

        AssertOwnerValueRefused(answer);
        AssertNothingWritten();
    }

    // ---- A declared owner path that does not resolve fails closed ----

    [Fact]
    public async Task UnresolvedOwnerPath_InsertNamingTheCaller_IsRefused_NeverTheSingleOwnerRule()
    {
        foreach (var owners in new object?[] { T1, new List<string> { T1 } })
        {
            Fake.ClearRecordedCalls(Collection);
            var answer = await AnswerOfAsync(() => ApplyAsync(Repository(Policies()), Therapist(T1),
                [EntityUpdateInfo<RtEntity>.CreateInsert(CaredPatient(_brokenPatientTypeId, owners))]), default);

            AssertOwnerValueRefused(answer);
            AssertNothingWritten();
        }
    }

    [Fact]
    public async Task UnresolvedOwnerPath_StoredRecord_IsOwnedByNobody_AndAnUpdateIsNotFound()
    {
        var stored = CaredPatient(_brokenPatientTypeId, T1);
        stored.RtCreatedBy = "front-desk";
        StoredEntities[stored.RtId] = stored;

        Assert.False(DataPermissionRules.IsOwnedBy(stored, Model.Cache, SecretTestModel.TenantId, NestedOwnerPath,
            RtSecurityContext.ForUser(T1, [OwnedRole])));
        var nameOnly = new RtEntity(_brokenPatientTypeId, stored.RtId);
        nameOnly.SetAttributeRawValue("Name", "renamed");
        var answer = await AnswerOfAsync(() => ApplyAsync(Repository(Policies()), Therapist(T1), [Update(nameOnly)]),
            stored.RtId);

        AssertNotFound(answer);
        AssertNothingWritten();
    }

    private RtOwnerAttributeKind Kind(RtCkId<CkTypeId> typeId) =>
        RtDataPermissionCkTypeHelper.GetOwnerAttributeKind(Model.Cache, SecretTestModel.TenantId, typeId);

    private RtEntity CaredPatient(RtCkId<CkTypeId> typeId, object? therapistIds, OctoObjectId? rtId = null)
    {
        var entity = new RtEntity(typeId, rtId ?? OctoObjectId.GenerateNewId());
        entity.SetAttributeRawValue("Name", "patient");
        entity.SetAttributeRawValue("Care",
            new RtRecord(_careRecordId, new Dictionary<string, object?> { ["TherapistIds"] = therapistIds }));
        return entity;
    }

    private RtDataPermissionEvaluator Evaluator(out IRuntimeRepository repository)
    {
        var runtimeRepository = A.Fake<IRuntimeRepository>();
        A.CallTo(() => runtimeRepository.TenantId).Returns(SecretTestModel.TenantId);
        A.CallTo(() => runtimeRepository.GetSessionAsync())
            .ReturnsLazily(() => Task.FromResult(A.Fake<IOctoSession>()));
        A.CallTo(() => runtimeRepository.GetRtEntityByRtIdAsync(A<IOctoSession>._, A<RtEntityId>._))
            .ReturnsLazily(call => Task.FromResult(
                StoredEntities.TryGetValue(call.GetArgument<RtEntityId>(1)!.RtId, out var e) ? e : null));
        var resolver = A.Fake<IDataPermissionResolver>();
        A.CallTo(() => resolver.GetPolicyTableAsync(runtimeRepository)).Returns(Task.FromResult(Policies()));
        repository = runtimeRepository;
        return new RtDataPermissionEvaluator(resolver, Model.Cache);
    }

    private RtEntity Patient(OctoObjectId rtId, object? owners)
    {
        var entity = new RtEntity(_patientTypeId, rtId);
        entity.SetAttributeRawValue("Name", "patient");
        entity.SetAttributeRawValue(OwnersAttribute, owners);
        return entity;
    }

    private RtEntity NameOnly(OctoObjectId rtId, string name)
    {
        var entity = new RtEntity(_patientTypeId, rtId);
        entity.SetAttributeRawValue("Name", name);
        return entity;
    }

    private RtEntity StorePatient(params string[] owners)
    {
        var entity = Patient(OctoObjectId.GenerateNewId(), owners.ToList());
        entity.RtCreatedBy = "front-desk";
        StoredEntities[entity.RtId] = entity;
        return entity;
    }

    private static EntityUpdateInfo<RtEntity> Update(RtEntity payload) =>
        EntityUpdateInfo<RtEntity>.CreateUpdate(new RtEntityId(payload.CkTypeId!, payload.RtId), payload);

    private List<string> Writes() => Fake.GetCalls(Collection)
        .Select(call => call.Method.Name)
        .Where(name => name.StartsWith("Insert") || name.StartsWith("Update") || name.StartsWith("Replace") ||
                       name.StartsWith("Upsert"))
        .ToList();

    private void AssertNothingWritten() => Assert.Empty(Writes());

    private static void AssertOwnerValueRefused(Answer answer)
    {
        Assert.True(answer.ExceptionType == nameof(RuntimeRepositoryException), $"Expected a refusal, got {answer}");
        Assert.Contains(DataPermissionRules.OwnerValueMessageNumber.ToString(),
            answer.MessageNumbers.Split(',', StringSplitOptions.RemoveEmptyEntries));
    }
}
