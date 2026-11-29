using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.Security;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Security;

/// <summary>
///     Under an owned-only Write grant on a type with a declared owner attribute, the owner value a change
///     writes must be the caller: an owner-scoped writer can neither plant a record in another subject's scope (insert)
///     nor move its own record there (update, replace). One test per abuse case of the invariant, on the real
///     write funnel (data-permission guard, <see cref="Repositories.BulkRtMutation" />, entity rule engine)
///     over an in-memory collection. Full-scope grants and system sessions are unchanged.
/// </summary>
public class OwnedOnlyOwnerValueTests : HiddenOrMissingWriteFixture
{
    private const string OwnedRole = "NoteOwner";
    private const string FullRole = "NoteAdmin";
    private const string NoteType = "Test/OwnedNote";
    private const string CardType = "Test/OwnedCard";
    private const string OwnerMaintenanceChannel = "Test/OwnerMaintenance";

    private readonly RtCkId<CkTypeId> _noteTypeId;
    private readonly RtCkId<CkTypeId> _cardTypeId;

    public OwnedOnlyOwnerValueTests()
    {
        // OwnedNote: owner = the String attribute Name. OwnedCard: owner = Primary.Key (nested record path).
        var noteGraph = OwnedType("OwnedNote", "Name", Model.Plain.AllAttributes.Values);
        var cardGraph = OwnedType("OwnedCard", "Primary.Key",
            Model.Plain.AllAttributes.Values.Where(a => a.AttributeName == "Name")
                .Concat(Model.Config.AllAttributes.Values.Where(a => a.AttributeName == "Primary")));
        RegisterGraph(noteGraph);
        RegisterGraph(cardGraph);
        _noteTypeId = noteGraph.CkTypeId.ToRtCkId();
        _cardTypeId = cardGraph.CkTypeId.ToRtCkId();
    }

    private static string Owner => SubjectOf(OwnedRole);

    private static RtDataPolicyTable OwnerPolicies() =>
        new(
        [
            // The Ordi shape: Read and Write on own records only.
            new RtDataPolicyRule("owned", new HashSet<string> { NoteType, CardType },
                [RtDataAction.Read, RtDataAction.Write, RtDataAction.Delete], true, false,
                new HashSet<string> { OwnedRole }),
            new RtDataPolicyRule("full", new HashSet<string> { NoteType, CardType },
                [RtDataAction.Read, RtDataAction.Write, RtDataAction.Delete], false, false,
                new HashSet<string> { FullRole })
        ]);

    // ---- Abuse case 1: create with a foreign owner ----

    [Fact]
    public async Task Insert_WithForeignOwner_IsRefusedAndNothingIsWritten()
    {
        var answer = await AnswerOfAsync(() => ApplyAsync(Repository(OwnerPolicies()), UserSession(OwnedRole),
            [EntityUpdateInfo<RtEntity>.CreateInsert(Note(OctoObjectId.GenerateNewId(), OtherUser))]), default);

        AssertOwnerValueRefused(answer);
        AssertNothingWritten();
    }

    [Fact]
    public async Task Insert_WithoutOwnerValue_IsRefused()
    {
        var answer = await AnswerOfAsync(() => ApplyAsync(Repository(OwnerPolicies()), UserSession(OwnedRole),
            [EntityUpdateInfo<RtEntity>.CreateInsert(Note(OctoObjectId.GenerateNewId(), null))]), default);

        AssertOwnerValueRefused(answer);
        AssertNothingWritten();
    }

    [Fact]
    public async Task Insert_WithTheCallerAsOwner_IsWritten()
    {
        await ApplyAsync(Repository(OwnerPolicies()), UserSession(OwnedRole),
            [EntityUpdateInfo<RtEntity>.CreateInsert(Note(OctoObjectId.GenerateNewId(), Owner))]);

        Assert.NotEmpty(Writes());
    }

    // ---- Abuse case 2: update / replace changing the owner ----

    [Fact]
    public async Task Update_OfOwnRecord_ChangingTheOwner_IsRefusedAndTheRecordIsUnchanged()
    {
        var stored = StoreNote(Owner);

        var answer = await AnswerOfAsync(() => ApplyAsync(Repository(OwnerPolicies()), UserSession(OwnedRole),
            [Update(Note(stored.RtId, OtherUser))]), stored.RtId);

        AssertOwnerValueRefused(answer);
        AssertNothingWritten();
        Assert.Equal(Owner, StoredEntities[stored.RtId].Attributes["Name"]);
    }

    [Fact]
    public async Task Replace_OfOwnRecord_DroppingTheOwner_IsRefused()
    {
        var stored = StoreNote(Owner);

        var answer = await AnswerOfAsync(() => ApplyAsync(Repository(OwnerPolicies()), UserSession(OwnedRole),
            [EntityUpdateInfo<RtEntity>.CreateReplace(new RtEntityId(_noteTypeId, stored.RtId),
                Note(stored.RtId, null))]), stored.RtId);

        AssertOwnerValueRefused(answer);
        AssertNothingWritten();
    }

    [Fact]
    public async Task Update_OfOwnRecord_NestedOwnerPathChangedToForeign_IsRefused()
    {
        var stored = Card(OctoObjectId.GenerateNewId(), Owner);
        StoredEntities[stored.RtId] = stored;

        var answer = await AnswerOfAsync(() => ApplyAsync(Repository(OwnerPolicies()), UserSession(OwnedRole),
            [EntityUpdateInfo<RtEntity>.CreateUpdate(new RtEntityId(_cardTypeId, stored.RtId),
                Card(stored.RtId, OtherUser))]), stored.RtId);

        AssertOwnerValueRefused(answer);
        AssertNothingWritten();
    }

    [Fact]
    public async Task Update_OfOwnRecord_WithoutTheOwnerAttribute_IsWritten()
    {
        var stored = StoreNote(Owner);
        var payload = new RtEntity(_noteTypeId, stored.RtId);
        payload.SetAttributeRawValue("Settings", null);

        await ApplyAsync(Repository(OwnerPolicies()), UserSession(OwnedRole), [Update(payload)]);

        Assert.NotEmpty(Writes());
    }

    // ---- Abuse case 3: bulk mutation ----

    [Fact]
    public async Task ChangeSet_WithOneForeignOwnerInsert_IsRefusedAsAWhole()
    {
        var answer = await AnswerOfAsync(() => ApplyAsync(Repository(OwnerPolicies()), UserSession(OwnedRole),
        [
            EntityUpdateInfo<RtEntity>.CreateInsert(Note(OctoObjectId.GenerateNewId(), Owner)),
            EntityUpdateInfo<RtEntity>.CreateInsert(Note(OctoObjectId.GenerateNewId(), OtherUser)),
            EntityUpdateInfo<RtEntity>.CreateInsert(Note(OctoObjectId.GenerateNewId(), Owner))
        ]), default);

        AssertOwnerValueRefused(answer);
        AssertNothingWritten();
    }

    // ---- Abuse case 5: CK method path (a handler writing with the caller's context or with service rights) ----

    [Fact]
    public async Task CallerContextSession_WithDeclaredWriteChannel_SettingAForeignOwner_IsRefused()
    {
        var stored = StoreNote(Owner);
        var session = A.Fake<IOctoSecureSession>();
        A.CallTo(() => session.SecurityContext).Returns(RtSecurityContext.ForUser(Owner, [OwnedRole])
            .WithWriteChannel(OwnerMaintenanceChannel));

        var answer = await AnswerOfAsync(() => ApplyAsync(Repository(OwnerPolicies()), session,
            [Update(Note(stored.RtId, OtherUser))]), stored.RtId);

        AssertOwnerValueRefused(answer);
        AssertNothingWritten();
    }

    [Fact]
    public async Task SystemSession_OfAMethodHandler_SettingTheOwner_IsWritten()
    {
        var stored = StoreNote(Owner);

        await ApplyAsync(Repository(OwnerPolicies()), SystemSession(), [Update(Note(stored.RtId, OtherUser))]);

        Assert.NotEmpty(Writes());
    }

    // ---- Unchanged: a full-scope Write grant may set any owner ----

    [Fact]
    public async Task FullScopeGrant_MaySetAnyOwner()
    {
        var stored = StoreNote(Owner);

        await ApplyAsync(Repository(OwnerPolicies()), UserSession(FullRole),
        [
            Update(Note(stored.RtId, OtherUser)),
            EntityUpdateInfo<RtEntity>.CreateInsert(Note(OctoObjectId.GenerateNewId(), OtherUser))
        ]);

        Assert.NotEmpty(Writes());
    }

    // ---- AB#10108: a stored record without a CK type (owner path cannot be resolved) ----

    private const string WriteOwnReadAllRole = "NoteWriterOwnReadAll";

    private static RtDataPolicyTable WriteOwnReadAllPolicies() =>
        new(
        [
            new RtDataPolicyRule("read-all", new HashSet<string> { NoteType }, [RtDataAction.Read], false, false,
                new HashSet<string> { WriteOwnReadAllRole }),
            new RtDataPolicyRule("write-own", new HashSet<string> { NoteType }, [RtDataAction.Write], true, false,
                new HashSet<string> { WriteOwnReadAllRole })
        ]);

    private RtEntity StoreUntypedNote(string owner)
    {
        var entity = StoreNote(owner);
        entity.CkTypeId = null;
        return entity;
    }

    [Fact]
    public async Task Update_OfAStoredRecordWithoutCkType_UnderAnOwnedOnlyWriteGrant_IsRefusedWith4973_NoException()
    {
        // Before: the owner path lookup threw a PersistenceException; now a clear 4973 refusal, nothing written.
        var subject = SubjectOf(WriteOwnReadAllRole);
        var stored = StoreUntypedNote(subject);
        var payload = new RtEntity(_noteTypeId, stored.RtId);
        payload.SetAttributeRawValue("Settings", null);

        var answer = await AnswerOfAsync(() => ApplyAsync(Repository(WriteOwnReadAllPolicies()),
            UserSession(WriteOwnReadAllRole), [Update(payload)]), stored.RtId);

        Assert.True(answer.ExceptionType == nameof(RuntimeRepositoryException), $"Expected a refusal, got {answer}");
        Assert.Contains("4973", answer.MessageNumbers.Split(',', StringSplitOptions.RemoveEmptyEntries));
        AssertNothingWritten();
    }

    [Fact]
    public async Task Update_OfAStoredRecordWithoutCkType_UnderAnOwnedOnlyReadGrant_AnswersNotFound_NoException()
    {
        // The visibility check comes first: a record whose owner cannot be judged is not the caller's, so it is hidden.
        var stored = StoreUntypedNote(Owner);
        var payload = new RtEntity(_noteTypeId, stored.RtId);
        payload.SetAttributeRawValue("Settings", null);

        var answer = await AnswerOfAsync(() => ApplyAsync(Repository(OwnerPolicies()), UserSession(OwnedRole),
            [Update(payload)]), stored.RtId);

        AssertNotFound(answer);
        AssertNothingWritten();
    }

    [Fact]
    public void IsOwnedBy_StoredRecordWithoutCkType_AndADeclaredOwnerPath_IsNeverOwned()
    {
        var entity = new RtEntity(_noteTypeId, OctoObjectId.GenerateNewId()) { CkTypeId = null };
        entity.SetAttributeRawValue("Name", Owner);

        Assert.False(DataPermissionRules.IsOwnedBy(entity, A.Fake<ConstructionKit.Contracts.Services.ICkCacheService>(),
            "tenant", "Name", RtSecurityContext.ForUser(Owner, [OwnedRole])));
    }

    // ---- The predicate itself ----

    [Theory]
    [InlineData(EntityModOptions.Insert, false, true)]
    [InlineData(EntityModOptions.Replace, false, true)]
    [InlineData(EntityModOptions.Update, false, false)]
    [InlineData(EntityModOptions.Update, true, true)]
    public void ChangeCarriesOwner_FollowsTheWriteSemantics(EntityModOptions modOption, bool payloadHasOwner,
        bool expected)
    {
        var payload = new RtEntity(_cardTypeId, OctoObjectId.GenerateNewId());
        if (payloadHasOwner)
        {
            payload.SetAttributeRawValue("Primary", Model.CredentialRecord("someone", null, includeValue: false));
        }

        Assert.Equal(expected, DataPermissionRules.ChangeCarriesOwner(modOption, payload, "primary.key"));
    }

    [Fact]
    public void GetIncomingOwnerValue_ValueOfAnotherShape_IsNoOwner()
    {
        var payload = new RtEntity(_noteTypeId, OctoObjectId.GenerateNewId());
        payload.SetAttributeRawValue("Name", 42);

        Assert.Null(DataPermissionRules.GetIncomingOwnerValue(payload, "Name"));
        Assert.Null(DataPermissionRules.GetIncomingOwnerValue(payload, "Name.Key"));
        Assert.Null(DataPermissionRules.GetIncomingOwnerValue(null, "Name"));
    }

    private static CkTypeGraph OwnedType(string name, string ownerAttributePath,
        IEnumerable<CkTypeAttributeGraph> attributes) =>
        new(new CkId<CkTypeId>($"Test-1.0.0/{name}"), false, false, true, [], null, null, [], [],
            attributes.ToDictionary(a => a.CkAttributeId, a => a), [], new CkGraphDirectedAssociations([]), name,
            false, ownerAttributePath: ownerAttributePath);

    private RtEntity Note(OctoObjectId rtId, string? owner)
    {
        var entity = new RtEntity(_noteTypeId, rtId);
        entity.SetAttributeRawValue("Name", owner);
        return entity;
    }

    private RtEntity Card(OctoObjectId rtId, string owner)
    {
        var entity = new RtEntity(_cardTypeId, rtId);
        entity.SetAttributeRawValue("Name", "card");
        entity.SetAttributeRawValue("Primary", Model.CredentialRecord(owner, null, includeValue: false));
        return entity;
    }

    private RtEntity StoreNote(string owner)
    {
        var entity = Note(OctoObjectId.GenerateNewId(), owner);
        entity.RtCreatedBy = owner;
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
