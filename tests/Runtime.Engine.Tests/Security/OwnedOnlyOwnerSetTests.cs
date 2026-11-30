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
///     AB#9436: a multi-valued owner attribute (an <c>ownerAttributePath</c> ending in a StringArray) is an owner set;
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

    private readonly RtCkId<CkTypeId> _patientTypeId;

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
    }

    private static RtDataPolicyTable Policies() =>
        new(
        [
            // The Ordi shape: therapists read and write the patients they treat, the front desk reads and writes all.
            new RtDataPolicyRule("owned", new HashSet<string> { PatientType },
                [RtDataAction.Read, RtDataAction.Write, RtDataAction.Delete], true, false,
                new HashSet<string> { OwnedRole }),
            new RtDataPolicyRule("full", new HashSet<string> { PatientType },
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
    public void IsOwnerAttributeMultiValued_FollowsTheDeclaredValueType()
    {
        Assert.True(RtDataPermissionCkTypeHelper.IsOwnerAttributeMultiValued(Model.Cache, SecretTestModel.TenantId,
            _patientTypeId));
        Assert.False(RtDataPermissionCkTypeHelper.IsOwnerAttributeMultiValued(Model.Cache, SecretTestModel.TenantId,
            new RtCkId<CkTypeId>("Test/Unknown")));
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
