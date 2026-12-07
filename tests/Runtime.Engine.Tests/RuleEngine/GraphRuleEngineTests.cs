using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using Meshmakers.Octo.Runtime.Engine.RuleEngine;
using Meshmakers.Octo.Runtime.Engine.Tests.Fixtures;
using TestCkModel.Generated.Test.v1;

namespace Meshmakers.Octo.Runtime.Engine.Tests.RuleEngine;

public class GraphRuleEngineTests(CacheServiceFixture fixture) : IClassFixture<CacheServiceFixture>
{
    #region Successful Validation Tests

    [Fact]
    public async Task ValidateAsync_EntityOnly_ReturnsSuccessfulResult()
    {
        // Arrange
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var entity = CreateEntity(TestCkIds.RtCkCountryTypeId);

        // Act
        var result = await engine.ValidateAsync(session, dataSource,
            [EntityUpdateInfo<RtEntity>.CreateInsert(entity)],
            originFileResolver, operationResult);

        // Assert
        Assert.Empty(result.RtAssociationsToCreate);
        Assert.Empty(result.RtAssociationsToDelete);
        Assert.True(operationResult.HasFatalErrors); // Missing mandatory association
    }

    [Fact]
    public async Task ValidateAsync_AssociationOnly_ReturnsSuccessfulResult()
    {
        // Arrange
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var target = CreateEntity(TestCkIds.RtCkContinentTypeId);
        SetupEntityRetrieval(dataSource, [origin, target]);

        // Act
        var result = await engine.ValidateAsync(session, dataSource,
            [
                AssociationUpdateInfo.CreateInsert(origin.ToRtEntityId(), target.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId)
            ],
            originFileResolver, operationResult);

        // Assert
        Assert.Single(result.RtAssociationsToCreate);
        Assert.Empty(result.RtAssociationsToDelete);
        Assert.False(operationResult.HasErrors);
    }

    [Fact]
    public async Task ValidateAsync_ValidComposition_CreatesAssociation()
    {
        // Arrange
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var target = CreateEntity(TestCkIds.RtCkContinentTypeId);
        SetupEntityRetrieval(dataSource, [origin, target]);
        SetupEmptyAssociations(dataSource);

        // Act
        var result = await engine.ValidateAsync(session, dataSource,
            [EntityUpdateInfo<RtEntity>.CreateInsert(origin)],
            [
                AssociationUpdateInfo.CreateInsert(origin.ToRtEntityId(), target.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId)
            ],
            originFileResolver, operationResult);

        // Assert
        Assert.Single(result.RtAssociationsToCreate);
        Assert.Empty(result.RtAssociationsToDelete);
        Assert.Empty(operationResult.Messages);
    }

    [Fact]
    public async Task ValidateAsync_ReplaceAssociation_ValidatesCorrectly()
    {
        // Arrange
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var oldTarget = CreateEntity(TestCkIds.RtCkContinentTypeId);
        var newTarget = CreateEntity(TestCkIds.RtCkContinentTypeId);


        SetupEntityRetrieval(dataSource, [origin, oldTarget, newTarget]);
        SetupEmptyAssociations(dataSource);
        SetupExistingAssociation(dataSource, origin, oldTarget, SystemCkIds.RtCkParentChildRoleId);

        // Act
        var result = await engine.ValidateAsync(session, dataSource,
            [EntityUpdateInfo<RtEntity>.CreateUpdate(origin.ToRtEntityId(), origin)],
            [
                AssociationUpdateInfo.CreateDelete(origin.ToRtEntityId(), oldTarget.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId),
                AssociationUpdateInfo.CreateInsert(origin.ToRtEntityId(), newTarget.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId)
            ],
            originFileResolver, operationResult);

        // Assert
        Assert.Single(result.RtAssociationsToCreate);
        Assert.Single(result.RtAssociationsToDelete);
        Assert.Empty(operationResult.Messages);
    }

    #endregion

    #region Error Validation Tests

    [Fact]
    public async Task ValidateAsync_MissingMandatoryAssociation_AddsError()
    {
        // Arrange
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);

        // Act
        await engine.ValidateAsync(session, dataSource,
            [EntityUpdateInfo<RtEntity>.CreateInsert(origin)],
            originFileResolver, operationResult);

        // Assert
        Assert.Single(operationResult.Messages);
        Assert.True(operationResult.HasFatalErrors);
        Assert.Equal(6, operationResult.Messages[0].MessageNumber);
    }

    [Fact]
    public async Task ValidateAsync_DeleteMandatoryAssociation_AddsError()
    {
        // Arrange
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var target = CreateEntity(TestCkIds.RtCkContinentTypeId);

        SetupEntityRetrieval(dataSource, [origin, target]);
        SetupExistingAssociation(dataSource, origin, target, SystemCkIds.RtCkParentChildRoleId);
        SetupMultiplicity(dataSource, origin, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Outbound,
            CurrentMultiplicity.One);

        // Act
        await engine.ValidateAsync(session, dataSource,
            [EntityUpdateInfo<RtEntity>.CreateUpdate(origin.ToRtEntityId(), origin)],
            [
                AssociationUpdateInfo.CreateDelete(origin.ToRtEntityId(), target.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId)
            ],
            originFileResolver, operationResult);

        // Assert
        Assert.Single(operationResult.Messages);
        Assert.True(operationResult.HasFatalErrors);
        Assert.Equal(13, operationResult.Messages[0].MessageNumber);
    }

    [Fact]
    public async Task ValidateAsync_CreateExistingAssociation_AddsError()
    {
        // Arrange
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var target = CreateEntity(TestCkIds.RtCkContinentTypeId);

        SetupEntityRetrieval(dataSource, [origin, target]);
        SetupExistingAssociationInGetRtAssociationsAsync(dataSource, origin, target, SystemCkIds.RtCkParentChildRoleId);

        // Act
        await engine.ValidateAsync(session, dataSource,
            [EntityUpdateInfo<RtEntity>.CreateInsert(origin)],
            [
                AssociationUpdateInfo.CreateInsert(origin.ToRtEntityId(), target.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId)
            ],
            originFileResolver, operationResult);

        // Assert
        Assert.Single(operationResult.Messages);
        Assert.True(operationResult.HasFatalErrors);
        Assert.Equal(16, operationResult.Messages[0].MessageNumber);
    }

    [Fact]
    public async Task ValidateAsync_DeleteNonExistentAssociation_AddsError()
    {
        // Arrange
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var target = CreateEntity(TestCkIds.RtCkContinentTypeId);

        SetupEntityRetrieval(dataSource, [origin, target]);
        A.CallTo(() => dataSource.GetRtAssociationOrDefaultAsync(A<IOctoSession>._,
                origin.ToRtEntityId(), target.ToRtEntityId(), SystemCkIds.RtCkParentChildRoleId))
            .Returns(Task.FromResult<RtAssociation?>(null));

        // Act
        await engine.ValidateAsync(session, dataSource,
            [EntityUpdateInfo<RtEntity>.CreateUpdate(origin.ToRtEntityId(), origin)],
            [
                AssociationUpdateInfo.CreateDelete(origin.ToRtEntityId(), target.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId)
            ],
            originFileResolver, operationResult);

        // Assert
        Assert.Single(operationResult.Messages);
        Assert.True(operationResult.HasFatalErrors);
        Assert.Equal(15, operationResult.Messages[0].MessageNumber);
    }

    [Fact]
    public async Task ValidateAsync_EntityNotFound_AddsError()
    {
        // Arrange
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var nonExistentTarget = CreateEntity(TestCkIds.RtCkContinentTypeId);

        SetupEntityRetrievalWithMissing(dataSource, [origin]);

        // Act
        await engine.ValidateAsync(session, dataSource,
            [],
            [
                AssociationUpdateInfo.CreateInsert(origin.ToRtEntityId(), nonExistentTarget.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId)
            ],
            originFileResolver, operationResult);

        // Assert
        Assert.Single(operationResult.Messages);
        Assert.True(operationResult.HasFatalErrors);
        Assert.Equal(9, operationResult.Messages[0].MessageNumber);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidateAsync_CallerEndStoredAsAnotherType_IsAnsweredExactlyLikeAMissingEnd(bool systemSession)
    {
        // AB#10489: the end is read raw by id within the collection, so a record of a sibling type is found. For a caller
        // it does not exist under the named type: the answer (messages and their count) is that of a missing end, so it
        // tells nothing about the record's existence. A system session keeps judging the end as found.
        async Task<string> AnswerAsync(bool storedAsTheSibling)
        {
            var (engine, systemFake, dataSource, operationResult, originFileResolver) = CreateTestObjects();
            var callerSession = A.Fake<IOctoSecureSession>();
            A.CallTo(() => callerSession.SecurityContext)
                .Returns(RtSecurityContext.ForUser("caller-10489", [], RtPrincipalKind.Client));
            var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);
            var probed = CreateEntity(TestCkIds.RtCkCountryTypeId); // stored as Country, named as Continent
            SetupEntityRetrievalWithMissing(dataSource, storedAsTheSibling ? [origin, probed] : [origin]);

            await engine.ValidateAsync(systemSession ? systemFake : callerSession, dataSource, [],
                [
                    AssociationUpdateInfo.CreateInsert(origin.ToRtEntityId(),
                        new RtEntityId(TestCkIds.RtCkContinentTypeId, probed.RtId), SystemCkIds.RtCkParentChildRoleId)
                ],
                originFileResolver, operationResult);
            // The message texts start with "<tenant id>: " and the fixture's tenant id is a random GUID; it is masked like
            // the probed id, so a GUID ending in a digit cannot read like a message number.
            return string.Join("|", operationResult.Messages.Select(m =>
                $"{m.MessageNumber}:{m.MessageText.Replace(probed.RtId.ToString(), "<rtId>").Replace(fixture.TenantId, "<tenant>")}"));
        }

        var measurements = new List<string>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == Meshmakers.Octo.Runtime.Engine.AuditTrails.StoredTypeWriteRefusals.MetricName)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            var tagArray = tags.ToArray();
            lock (measurements)
            {
                measurements.Add($"{tagArray.Single(t => t.Key == "path").Value}/" +
                                 $"{tagArray.Single(t => t.Key == "reason").Value}");
            }
        });
        listener.Start();

        var siblingAnswer = await AnswerAsync(storedAsTheSibling: true);
        var missingAnswer = await AnswerAsync(storedAsTheSibling: false);

        Assert.StartsWith("9:", missingAnswer);
        if (systemSession)
        {
            // No message with number 9 (entity does not exist): judged per message by its number, never as a substring
            // of the joined text, which also holds message texts.
            Assert.DoesNotContain(siblingAnswer.Split('|'), m => m.StartsWith("9:", StringComparison.Ordinal));
        }
        else
        {
            Assert.Equal(missingAnswer, siblingAnswer);
            // AB#10499: the refusal is counted like every other refusal of the stored-type step (bounded labels).
            Assert.Contains("graph_validation/another_type", measurements);
        }
    }

    [Fact]
    public async Task ValidateAsync_ViolateOneMultiplicity_AddsError()
    {
        // Arrange
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var target1 = CreateEntity(TestCkIds.RtCkContinentTypeId);
        var target2 = CreateEntity(TestCkIds.RtCkContinentTypeId);

        SetupEntityRetrieval(dataSource, [origin, target1, target2]);
        SetupEmptyAssociations(dataSource);
        SetupMultiplicity(dataSource, origin, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Outbound,
            CurrentMultiplicity.One);

        // Act
        await engine.ValidateAsync(session, dataSource,
            [EntityUpdateInfo<RtEntity>.CreateUpdate(origin.ToRtEntityId(), origin)],
            [
                AssociationUpdateInfo.CreateInsert(origin.ToRtEntityId(), target1.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId),
                AssociationUpdateInfo.CreateInsert(origin.ToRtEntityId(), target2.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId)
            ],
            originFileResolver, operationResult);

        // Assert
        Assert.Single(operationResult.Messages);
        Assert.True(operationResult.HasFatalErrors);
        Assert.Equal(14, operationResult.Messages[0].MessageNumber);
    }

    [Fact]
    public async Task ValidateAsync_CreateMultipleParentsFromEmpty_AddsError()
    {
        // Bug 1922: a to-one role (ParentChild outbound = Parent) must not gain multiple targets
        // in a single mutation even when no association exists yet (currentMultiplicity == Zero).
        // Arrange
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var target1 = CreateEntity(TestCkIds.RtCkContinentTypeId);
        var target2 = CreateEntity(TestCkIds.RtCkContinentTypeId);

        SetupEntityRetrieval(dataSource, [origin, target1, target2]);
        SetupEmptyAssociations(dataSource);
        // Note: no SetupMultiplicity → currentMultiplicity defaults to Zero (node has no parent yet).

        // Act — create two parents in one batch
        await engine.ValidateAsync(session, dataSource,
            [EntityUpdateInfo<RtEntity>.CreateUpdate(origin.ToRtEntityId(), origin)],
            [
                AssociationUpdateInfo.CreateInsert(origin.ToRtEntityId(), target1.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId),
                AssociationUpdateInfo.CreateInsert(origin.ToRtEntityId(), target2.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId)
            ],
            originFileResolver, operationResult);

        // Assert
        Assert.Single(operationResult.Messages);
        Assert.True(operationResult.HasFatalErrors);
        Assert.Equal(14, operationResult.Messages[0].MessageNumber);
    }

    [Fact]
    public async Task ValidateAsync_AddParentToExistingParent_AddsError()
    {
        // Bug 1922: adding a second parent to a node that already has one (currentMultiplicity == One)
        // must be rejected for the to-one ParentChild role.
        // Arrange
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var newParent = CreateEntity(TestCkIds.RtCkContinentTypeId);

        SetupEntityRetrieval(dataSource, [origin, newParent]);
        SetupEmptyAssociations(dataSource);
        SetupMultiplicity(dataSource, origin, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Outbound,
            CurrentMultiplicity.One);

        // Act — add a single additional parent without removing the existing one
        await engine.ValidateAsync(session, dataSource,
            [EntityUpdateInfo<RtEntity>.CreateUpdate(origin.ToRtEntityId(), origin)],
            [
                AssociationUpdateInfo.CreateInsert(origin.ToRtEntityId(), newParent.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId)
            ],
            originFileResolver, operationResult);

        // Assert
        Assert.Single(operationResult.Messages);
        Assert.True(operationResult.HasFatalErrors);
        Assert.Equal(14, operationResult.Messages[0].MessageNumber);
    }

    #endregion

    #region Entity Deletion Tests

    [Fact]
    public async Task ValidateAsync_DeleteEntity_SchedulesAssociationDeletion()
    {
        // Arrange
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var entity = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var associatedEntity = CreateEntity(TestCkIds.RtCkContinentTypeId);
        var association = CreateAssociation(entity, associatedEntity, SystemCkIds.RtCkParentChildRoleId);
        var dict = new Dictionary<RtEntityId, ResultSet<RtAssociation>>
        {
            { entity.ToRtEntityId(), new ResultSet<RtAssociation>([association], 1, null, null) }
        };

        A.CallTo(() =>
                dataSource.GetRtAssociationsAsync(session, new[] { entity.ToRtEntityId() },
                    A<RtAssociationExtendedQueryOptions>._))
            .Returns(new AssociationMultipleOriginResultSet(dict));

        // Act
        var result = await engine.ValidateAsync(session, dataSource,
            [EntityUpdateInfo<RtEntity>.CreateDelete(entity.ToRtEntityId())],
            originFileResolver, operationResult);

        // Assert
        Assert.Single(result.RtAssociationsToDelete);
        Assert.Equal(association, result.RtAssociationsToDelete[0]);
    }

    [Fact]
    public async Task ValidateAsync_DeleteEntityAndAssociation_NoCardinalityError()
    {
        // Arrange
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var target = CreateEntity(TestCkIds.RtCkContinentTypeId);

        SetupEntityRetrieval(dataSource, [origin, target]);
        SetupExistingAssociation(dataSource, origin, target, SystemCkIds.RtCkParentChildRoleId);
        SetupMultiplicity(dataSource, origin, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Outbound,
            CurrentMultiplicity.One);

        // Act - Delete both entity and association
        await engine.ValidateAsync(session, dataSource,
            [EntityUpdateInfo<RtEntity>.CreateDelete(origin.ToRtEntityId())],
            [
                AssociationUpdateInfo.CreateDelete(origin.ToRtEntityId(), target.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId)
            ],
            originFileResolver, operationResult);

        // Assert - No cardinality error should occur since entity is being deleted
        Assert.DoesNotContain(operationResult.Messages, m => m.MessageNumber == 13);
        Assert.False(operationResult.HasFatalErrors);
    }

    #endregion

    #region Entity Deletion Edge Cases

    [Fact]
    public async Task ValidateAsync_DeleteTargetEntityWithMandatoryInboundAssociation_NoCardinalityError()
    {
        // Arrange
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var target = CreateEntity(TestCkIds.RtCkContinentTypeId);

        SetupEntityRetrieval(dataSource, [origin, target]);
        SetupExistingAssociation(dataSource, origin, target, SystemCkIds.RtCkParentChildRoleId);
        SetupMultiplicity(dataSource, target, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Inbound,
            CurrentMultiplicity.One);

        // Act - Delete target entity and the association pointing to it
        await engine.ValidateAsync(session, dataSource,
            [EntityUpdateInfo<RtEntity>.CreateDelete(target.ToRtEntityId())],
            [
                AssociationUpdateInfo.CreateDelete(origin.ToRtEntityId(), target.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId)
            ],
            originFileResolver, operationResult);

        // Assert - No cardinality error should occur since target entity is being deleted
        Assert.DoesNotContain(operationResult.Messages, m => m.MessageNumber == 13);
        Assert.False(operationResult.HasFatalErrors);
    }

    #endregion

    #region Batch Delete Optimization Tests

    [Fact]
    public async Task ValidateAsync_DeleteMultipleEntities_BatchesAssociationLookup()
    {
        // Arrange — two entities being deleted, each with one association
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var entity1 = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var entity2 = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var target1 = CreateEntity(TestCkIds.RtCkContinentTypeId);
        var target2 = CreateEntity(TestCkIds.RtCkContinentTypeId);
        var assoc1 = CreateAssociation(entity1, target1, SystemCkIds.RtCkParentChildRoleId);
        var assoc2 = CreateAssociation(entity2, target2, SystemCkIds.RtCkParentChildRoleId);

        // Mock the batch call — both entity IDs are passed together
        A.CallTo(() =>
                dataSource.GetRtAssociationsAsync(session,
                    A<IEnumerable<RtEntityId>>._,
                    A<RtAssociationExtendedQueryOptions>._))
            .ReturnsLazily((IOctoSession _, IEnumerable<RtEntityId> ids, RtAssociationExtendedQueryOptions _) =>
            {
                var idList = ids.ToList();
                var dict = new Dictionary<RtEntityId, ResultSet<RtAssociation>>();
                foreach (var id in idList)
                {
                    if (id.Equals(entity1.ToRtEntityId()))
                        dict[id] = new ResultSet<RtAssociation>([assoc1], 1, null, null);
                    else if (id.Equals(entity2.ToRtEntityId()))
                        dict[id] = new ResultSet<RtAssociation>([assoc2], 1, null, null);
                    else
                        dict[id] = new ResultSet<RtAssociation>([], 0, null, null);
                }
                return Task.FromResult<IMultipleOriginResultSet<RtAssociation>>(
                    new AssociationMultipleOriginResultSet(dict));
            });

        // Act — delete both entities at once
        var result = await engine.ValidateAsync(session, dataSource,
            [
                EntityUpdateInfo<RtEntity>.CreateDelete(entity1.ToRtEntityId()),
                EntityUpdateInfo<RtEntity>.CreateDelete(entity2.ToRtEntityId())
            ],
            originFileResolver, operationResult);

        // Assert — both associations should be scheduled for deletion
        Assert.Equal(2, result.RtAssociationsToDelete.Count);
        Assert.Contains(result.RtAssociationsToDelete, a => a.AssociationId == assoc1.AssociationId);
        Assert.Contains(result.RtAssociationsToDelete, a => a.AssociationId == assoc2.AssociationId);

        // Verify only ONE batch call was made, not two individual calls
        A.CallTo(() =>
                dataSource.GetRtAssociationsAsync(session,
                    A<IEnumerable<RtEntityId>>._,
                    A<RtAssociationExtendedQueryOptions>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task ValidateAsync_DeleteMultipleAssociations_BatchesLookup()
    {
        // Arrange — two associations being deleted in batch
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var origin1 = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var target1 = CreateEntity(TestCkIds.RtCkContinentTypeId);
        var origin2 = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var target2 = CreateEntity(TestCkIds.RtCkContinentTypeId);

        SetupEntityRetrieval(dataSource, [origin1, target1, origin2, target2]);

        var assoc1 = CreateAssociation(origin1, target1, SystemCkIds.RtCkParentChildRoleId);
        var assoc2 = CreateAssociation(origin2, target2, SystemCkIds.RtCkParentChildRoleId);

        // Mock the batch RtOriginTargetPair call
        A.CallTo(() => dataSource.GetRtAssociationsAsync(A<IOctoSession>._,
                A<IEnumerable<RtOriginTargetPair>>._,
                A<RtAssociationBaseQueryOptions>._))
            .Returns(Task.FromResult<IReadOnlyList<RtAssociation>>([assoc1, assoc2]));

        // Act
        var result = await engine.ValidateAsync(session, dataSource,
            [
                EntityUpdateInfo<RtEntity>.CreateUpdate(origin1.ToRtEntityId(), origin1),
                EntityUpdateInfo<RtEntity>.CreateUpdate(origin2.ToRtEntityId(), origin2)
            ],
            [
                AssociationUpdateInfo.CreateDelete(origin1.ToRtEntityId(), target1.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId),
                AssociationUpdateInfo.CreateDelete(origin2.ToRtEntityId(), target2.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId)
            ],
            originFileResolver, operationResult);

        // Assert — both associations should be found and scheduled for deletion
        Assert.Equal(2, result.RtAssociationsToDelete.Count);
        Assert.False(operationResult.HasFatalErrors);
    }

    [Fact]
    public async Task ValidateAsync_DeleteMultipleAssociations_PartiallyMissing_ReportsErrors()
    {
        // Arrange — two delete requests, only one association exists
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var origin1 = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var target1 = CreateEntity(TestCkIds.RtCkContinentTypeId);
        var origin2 = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var target2 = CreateEntity(TestCkIds.RtCkContinentTypeId);

        SetupEntityRetrieval(dataSource, [origin1, target1, origin2, target2]);

        var assoc1 = CreateAssociation(origin1, target1, SystemCkIds.RtCkParentChildRoleId);

        // Only assoc1 exists, assoc2 does not
        A.CallTo(() => dataSource.GetRtAssociationsAsync(A<IOctoSession>._,
                A<IEnumerable<RtOriginTargetPair>>._,
                A<RtAssociationBaseQueryOptions>._))
            .Returns(Task.FromResult<IReadOnlyList<RtAssociation>>([assoc1]));

        // Act
        var result = await engine.ValidateAsync(session, dataSource,
            [
                EntityUpdateInfo<RtEntity>.CreateUpdate(origin1.ToRtEntityId(), origin1),
                EntityUpdateInfo<RtEntity>.CreateUpdate(origin2.ToRtEntityId(), origin2)
            ],
            [
                AssociationUpdateInfo.CreateDelete(origin1.ToRtEntityId(), target1.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId),
                AssociationUpdateInfo.CreateDelete(origin2.ToRtEntityId(), target2.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId)
            ],
            originFileResolver, operationResult);

        // Assert — one found, one error
        Assert.Single(result.RtAssociationsToDelete);
        Assert.Single(operationResult.Messages);
        Assert.Equal(15, operationResult.Messages[0].MessageNumber); // AssociationDoesNotExist
    }

    #endregion

    #region Duplicated Association Tests

    // Invariant: a revoked association has no remaining copy. An association stored more than once (written before
    // the store enforced uniqueness) is deleted completely and a create of it is refused with AssociationAlreadyExists.

    [Fact]
    public async Task ValidateAsync_DeleteOfAnAssociationStoredTwice_DeletesBothCopies()
    {
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var target = CreateEntity(TestCkIds.RtCkContinentTypeId);
        SetupEntityRetrieval(dataSource, [origin, target]);
        var copies = SetupStoredCopies(dataSource, origin, target, SystemCkIds.RtCkParentChildRoleId, 2);

        var result = await engine.ValidateAsync(session, dataSource,
            [
                AssociationUpdateInfo.CreateDelete(origin.ToRtEntityId(), target.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId)
            ],
            originFileResolver, operationResult);

        Assert.False(operationResult.HasErrors || operationResult.HasFatalErrors, operationResult.GetMessages());
        Assert.Equal(copies.Select(c => c.AssociationId).Order(),
            result.RtAssociationsToDelete.Select(a => a.AssociationId).Order());
    }

    [Fact]
    public async Task ValidateAsync_DeleteOfEveryCopyOfAMandatoryToOneAssociation_IsRefusedLikeASingleCopy()
    {
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var target = CreateEntity(TestCkIds.RtCkContinentTypeId);
        SetupEntityRetrieval(dataSource, [origin, target]);
        var copies = SetupStoredCopies(dataSource, origin, target, SystemCkIds.RtCkParentChildRoleId, 2);
        SetupMultiplicity(dataSource, origin, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Outbound,
            CurrentMultiplicity.Many);
        SetupStoredEdgesOf(dataSource, origin, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Outbound, copies);

        await engine.ValidateAsync(session, dataSource,
            [
                AssociationUpdateInfo.CreateDelete(origin.ToRtEntityId(), target.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId)
            ],
            originFileResolver, operationResult);

        // The same message as for the delete of a single stored copy (cardinality violation on delete).
        Assert.True(operationResult.HasFatalErrors);
        Assert.Contains(operationResult.Messages, m => m.MessageNumber == 13);
    }

    [Fact]
    public async Task ValidateAsync_DeleteOnTheManyValuedSideOfARole_MakesNoExtraRead()
    {
        // The inbound side of System/ParentChild is many-valued: a stored count of "Many" there is normal and must not
        // cost the read of the stored edges.
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var target = CreateEntity(TestCkIds.RtCkContinentTypeId);
        SetupEntityRetrieval(dataSource, [origin, target]);
        var copies = SetupStoredCopies(dataSource, origin, target, SystemCkIds.RtCkParentChildRoleId, 2);
        SetupMultiplicity(dataSource, target, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Inbound,
            CurrentMultiplicity.Many);
        SetupStoredEdgesOf(dataSource, target, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Inbound, copies);

        await engine.ValidateAsync(session, dataSource,
            [
                AssociationUpdateInfo.CreateDelete(origin.ToRtEntityId(), target.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId)
            ],
            originFileResolver, operationResult);

        Assert.DoesNotContain(operationResult.Messages, m => m.MessageNumber == 13);
        A.CallTo(() => dataSource.GetRtAssociationsAsync(A<IOctoSession>._, A<IEnumerable<RtEntityId>>._,
            A<RtAssociationExtendedQueryOptions>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task ValidateAsync_DeleteOfPartOfTheStoredEdgesOfAToOneRole_IsNotRefused()
    {
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var target = CreateEntity(TestCkIds.RtCkContinentTypeId);
        var otherTarget = CreateEntity(TestCkIds.RtCkContinentTypeId);
        SetupEntityRetrieval(dataSource, [origin, target, otherTarget]);
        var copies = SetupStoredCopies(dataSource, origin, target, SystemCkIds.RtCkParentChildRoleId, 1);
        SetupMultiplicity(dataSource, origin, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Outbound,
            CurrentMultiplicity.Many);
        // Stored: the edge to target and a second, different edge to otherTarget (inconsistent to-one data).
        SetupStoredEdgesOf(dataSource, origin, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Outbound,
            [copies[0], CreateAssociation(origin, otherTarget, SystemCkIds.RtCkParentChildRoleId)]);

        await engine.ValidateAsync(session, dataSource,
            [
                AssociationUpdateInfo.CreateDelete(origin.ToRtEntityId(), target.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId)
            ],
            originFileResolver, operationResult);

        Assert.DoesNotContain(operationResult.Messages, m => m.MessageNumber == 13);
    }

    [Fact]
    public async Task ValidateAsync_DeleteOfEveryStoredEdgeWithAReplacementCreate_IsNotRefused()
    {
        // Inconsistent to-one data: two different stored edges A and B. The batch deletes both and creates C, so one
        // edge is left - valid, and not refused although every stored edge is deleted.
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var targetA = CreateEntity(TestCkIds.RtCkContinentTypeId);
        var targetB = CreateEntity(TestCkIds.RtCkContinentTypeId);
        var targetC = CreateEntity(TestCkIds.RtCkContinentTypeId);
        SetupEntityRetrieval(dataSource, [origin, targetA, targetB, targetC]);
        List<RtAssociation> stored =
        [
            CreateAssociation(origin, targetA, SystemCkIds.RtCkParentChildRoleId),
            CreateAssociation(origin, targetB, SystemCkIds.RtCkParentChildRoleId)
        ];
        A.CallTo(() => dataSource.GetRtAssociationsAsync(A<IOctoSession>._, A<IEnumerable<RtOriginTargetPair>>._,
                A<RtAssociationBaseQueryOptions>._))
            .Returns(stored);
        A.CallTo(() => dataSource.GetRtAssociationsAsync(A<IOctoSession>._, A<IEnumerable<RtOriginTargetPair>>._,
                A<RtAssociationExtendedQueryOptions>._))
            .Returns(stored);
        SetupMultiplicity(dataSource, origin, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Outbound,
            CurrentMultiplicity.Many);
        SetupStoredEdgesOf(dataSource, origin, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Outbound, stored);

        var result = await engine.ValidateAsync(session, dataSource,
            [EntityUpdateInfo<RtEntity>.CreateUpdate(origin.ToRtEntityId(), origin)],
            [
                AssociationUpdateInfo.CreateDelete(origin.ToRtEntityId(), targetA.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId),
                AssociationUpdateInfo.CreateDelete(origin.ToRtEntityId(), targetB.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId),
                AssociationUpdateInfo.CreateInsert(origin.ToRtEntityId(), targetC.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId)
            ],
            originFileResolver, operationResult);

        Assert.DoesNotContain(operationResult.Messages, m => m.MessageNumber == 13);
        Assert.Equal(2, result.RtAssociationsToDelete.Count);
        Assert.Single(result.RtAssociationsToCreate);
    }

    [Fact]
    public async Task ValidateAsync_DeleteNamedTwiceOfAnAssociationStoredThreeTimes_DeletesEachCopyOnce()
    {
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var target = CreateEntity(TestCkIds.RtCkContinentTypeId);
        SetupEntityRetrieval(dataSource, [origin, target]);
        var copies = SetupStoredCopies(dataSource, origin, target, SystemCkIds.RtCkParentChildRoleId, 3);
        var delete = AssociationUpdateInfo.CreateDelete(origin.ToRtEntityId(), target.ToRtEntityId(),
            SystemCkIds.RtCkParentChildRoleId);

        var result = await engine.ValidateAsync(session, dataSource, [delete, delete], originFileResolver,
            operationResult);

        Assert.False(operationResult.HasErrors || operationResult.HasFatalErrors, operationResult.GetMessages());
        Assert.Equal(copies.Select(c => c.AssociationId).Order(),
            result.RtAssociationsToDelete.Select(a => a.AssociationId).Order());
    }

    [Fact]
    public async Task ValidateAsync_CreateOfAnAssociationStoredTwice_AnswersAssociationAlreadyExists()
    {
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var target = CreateEntity(TestCkIds.RtCkContinentTypeId);
        SetupEntityRetrieval(dataSource, [origin, target]);
        SetupStoredCopies(dataSource, origin, target, SystemCkIds.RtCkParentChildRoleId, 2);

        var result = await engine.ValidateAsync(session, dataSource,
            [
                AssociationUpdateInfo.CreateInsert(origin.ToRtEntityId(), target.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId)
            ],
            originFileResolver, operationResult);

        Assert.Empty(result.RtAssociationsToCreate);
        Assert.Contains(operationResult.Messages, m => m.MessageNumber == 16);
    }

    [Fact]
    public async Task ValidateAsync_CreateNamedTwiceInOneBatch_CreatesOneAssociation()
    {
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var target = CreateEntity(TestCkIds.RtCkContinentTypeId);
        SetupEntityRetrieval(dataSource, [origin, target]);
        SetupEmptyAssociations(dataSource);
        var create = AssociationUpdateInfo.CreateInsert(origin.ToRtEntityId(), target.ToRtEntityId(),
            SystemCkIds.RtCkParentChildRoleId);

        var result = await engine.ValidateAsync(session, dataSource, [create, create], originFileResolver,
            operationResult);

        Assert.Single(result.RtAssociationsToCreate);
        Assert.False(operationResult.HasErrors || operationResult.HasFatalErrors, operationResult.GetMessages());
    }

    [Fact]
    public async Task ValidateAsync_DeleteOfADuplicatedAssociation_LeavesOtherEdgesOfTheOriginIntact()
    {
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var target = CreateEntity(TestCkIds.RtCkContinentTypeId);
        var otherTarget = CreateEntity(TestCkIds.RtCkContinentTypeId);
        SetupEntityRetrieval(dataSource, [origin, target, otherTarget]);
        var copies = SetupStoredCopies(dataSource, origin, target, SystemCkIds.RtCkParentChildRoleId, 2);
        var otherEdge = CreateAssociation(origin, otherTarget, SystemCkIds.RtCkParentChildRoleId);
        // The store answers the pair lookup with an unrelated edge of the same origin and role as well.
        A.CallTo(() => dataSource.GetRtAssociationsAsync(A<IOctoSession>._, A<IEnumerable<RtOriginTargetPair>>._,
                A<RtAssociationBaseQueryOptions>._))
            .Returns(copies.Append(otherEdge).ToList());

        var result = await engine.ValidateAsync(session, dataSource,
            [
                AssociationUpdateInfo.CreateDelete(origin.ToRtEntityId(), target.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId)
            ],
            originFileResolver, operationResult);

        Assert.False(operationResult.HasErrors || operationResult.HasFatalErrors, operationResult.GetMessages());
        Assert.Equal(copies.Select(c => c.AssociationId).Order(),
            result.RtAssociationsToDelete.Select(a => a.AssociationId).Order());
        Assert.DoesNotContain(result.RtAssociationsToDelete, a => a.AssociationId == otherEdge.AssociationId);
    }

    [Fact]
    public async Task ValidateAsync_DeleteOfEveryCopyOfAMandatoryToOneInboundAssociation_IsRefused()
    {
        // No shipped CK model has a mandatory to-one inbound role, so the target type's graph is given one here:
        // the inbound side of System/ParentChild on Continent becomes multiplicity One.
        var (engine, session, dataSource, operationResult, originFileResolver) =
            CreateTestObjects(withMandatoryToOneInbound: (TestCkIds.RtCkContinentTypeId,
                SystemCkIds.RtCkParentChildRoleId));
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var target = CreateEntity(TestCkIds.RtCkContinentTypeId);
        SetupEntityRetrieval(dataSource, [origin, target]);
        var copies = SetupStoredCopies(dataSource, origin, target, SystemCkIds.RtCkParentChildRoleId, 2);
        SetupMultiplicity(dataSource, target, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Inbound,
            CurrentMultiplicity.Many);
        SetupStoredEdgesOf(dataSource, target, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Inbound, copies);

        await engine.ValidateAsync(session, dataSource,
            [
                AssociationUpdateInfo.CreateDelete(origin.ToRtEntityId(), target.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId)
            ],
            originFileResolver, operationResult);

        Assert.Contains(operationResult.Messages, m => m.MessageNumber == 13);
        // The refusal comes from the inbound side: the stored edges of the target were read inbound.
        A.CallTo(() => dataSource.GetRtAssociationsAsync(A<IOctoSession>._,
                A<IEnumerable<RtEntityId>>.That.Matches(ids => ids.Contains(target.ToRtEntityId())),
                A<RtAssociationExtendedQueryOptions>.That.Matches(o => o.Direction == GraphDirections.Inbound)))
            .MustHaveHappened();
    }

    [Fact]
    public async Task ValidateAsync_DeleteOfEveryCopyOfAMandatoryToOneInboundAssociationWithAReplacement_IsNotRefused()
    {
        var (engine, session, dataSource, operationResult, originFileResolver) =
            CreateTestObjects(withMandatoryToOneInbound: (TestCkIds.RtCkContinentTypeId,
                SystemCkIds.RtCkParentChildRoleId));
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var replacementOrigin = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var target = CreateEntity(TestCkIds.RtCkContinentTypeId);
        SetupEntityRetrieval(dataSource, [origin, replacementOrigin, target]);
        var copies = SetupStoredCopies(dataSource, origin, target, SystemCkIds.RtCkParentChildRoleId, 2);
        SetupMultiplicity(dataSource, target, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Inbound,
            CurrentMultiplicity.Many);
        SetupStoredEdgesOf(dataSource, target, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Inbound, copies);

        var result = await engine.ValidateAsync(session, dataSource,
            [
                AssociationUpdateInfo.CreateDelete(origin.ToRtEntityId(), target.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId),
                AssociationUpdateInfo.CreateInsert(replacementOrigin.ToRtEntityId(), target.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId)
            ],
            originFileResolver, operationResult);

        Assert.DoesNotContain(operationResult.Messages, m => m.MessageNumber == 13);
        Assert.Equal(2, result.RtAssociationsToDelete.Count);
        Assert.Single(result.RtAssociationsToCreate);
    }

    [Fact]
    public async Task ValidateAsync_DeleteOfAMandatoryToOneAssociationWhoseStoredEdgesReadEmpty_IsRefused()
    {
        // The stored count says "Many", but the follow-up read finds nothing (a concurrent delete or an inconsistent
        // read): the guard fails closed and refuses like the delete of every copy.
        var (engine, session, dataSource, operationResult, originFileResolver) = CreateTestObjects();
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);
        var target = CreateEntity(TestCkIds.RtCkContinentTypeId);
        SetupEntityRetrieval(dataSource, [origin, target]);
        SetupStoredCopies(dataSource, origin, target, SystemCkIds.RtCkParentChildRoleId, 2);
        SetupMultiplicity(dataSource, origin, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Outbound,
            CurrentMultiplicity.Many);
        SetupStoredEdgesOf(dataSource, origin, SystemCkIds.RtCkParentChildRoleId, GraphDirections.Outbound, []);

        await engine.ValidateAsync(session, dataSource,
            [
                AssociationUpdateInfo.CreateDelete(origin.ToRtEntityId(), target.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId)
            ],
            originFileResolver, operationResult);

        Assert.True(operationResult.HasFatalErrors);
        Assert.Contains(operationResult.Messages, m => m.MessageNumber == 13);
    }

    #endregion

    #region Helper Methods

    private (GraphRuleEngine engine, IOctoSession session, IRepositoryDataSource dataSource,
        OperationResult operationResult, IOriginFileResolver originFileResolver) CreateTestObjects(
        (RtCkId<CkTypeId> TargetType, RtCkId<CkAssociationRoleId> RoleId)? withMandatoryToOneInbound = null)
    {
        var ckCacheService = fixture.GetCacheServiceAsync().Result;
        if (withMandatoryToOneInbound is { } patch)
        {
            ckCacheService = WithMandatoryToOneInbound(ckCacheService, patch.TargetType, patch.RoleId);
        }

        var engine = new GraphRuleEngine(ckCacheService);
        var session = A.Fake<IOctoSession>();
        var dataSource = A.Fake<IRepositoryDataSource>();
        var operationResult = new OperationResult();
        var originFileResolver = new OriginFileResolver("Test");

        A.CallTo(() => dataSource.TenantId).Returns(fixture.TenantId);
        A.CallTo(() =>
                dataSource.CreateTransientRtAssociation(A<RtEntityId>._, A<RtCkId<CkAssociationRoleId>>._,
                    A<RtEntityId>._))
            .ReturnsLazily((RtEntityId origin, RtCkId<CkAssociationRoleId> roleId, RtEntityId target) =>
                CreateAssociation(origin, target, roleId));

        return (engine, session, dataSource, operationResult, originFileResolver);
    }

    /// <summary>
    ///     The cache of the fixture, except that the inbound side of <paramref name="roleId" /> on
    ///     <paramref name="targetType" /> has multiplicity One (a mandatory to-one inbound role).
    /// </summary>
    private ICkCacheService WithMandatoryToOneInbound(ICkCacheService inner, RtCkId<CkTypeId> targetType,
        RtCkId<CkAssociationRoleId> roleId)
    {
        var graph = inner.GetRtCkType(fixture.TenantId, targetType);
        var inbound = graph.Associations.In.All
            .Select(a => a.CkRoleId.ToRtCkId() == roleId
                ? new CkTypeAssociationGraph(a.NavigationPropertyName, MultiplicitiesDto.One, a.CkRoleId,
                    a.OriginCkTypeId, a.TargetCkTypeId, a.TargetAttributes)
                : a)
            .ToList();
        Assert.Contains(inbound, a => a.Multiplicity == MultiplicitiesDto.One);
        var patched = new CkTypeGraph(graph.CkTypeId, graph.IsAbstract, graph.IsFinal, graph.IsCollectionRoot,
            graph.BaseTypes, graph.DerivedFromCkTypeId, graph.DefiningCollectionRootCkTypeId, graph.DerivedTypes,
            graph.DefinedAttributes, graph.AllAttributes, graph.Indexes,
            new CkGraphDirectedAssociations(graph.Associations.DefinedAssociations,
                new CkGraphAssociationInheritance(inbound, []), graph.Associations.Out),
            graph.Description ?? string.Empty, graph.EnableChangeStreamPreAndPostImages);

        var cache = A.Fake<ICkCacheService>(o => o.Wrapping(inner));
        A.CallTo(() => cache.GetRtCkType(fixture.TenantId, targetType)).Returns(patched);
        return cache;
    }

    private static RtEntity CreateEntity(RtCkId<CkTypeId> ckTypeId)
    {
        return new RtEntity
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = ckTypeId
        };
    }

    private static RtAssociation CreateAssociation(RtEntity origin, RtEntity target, RtCkId<CkAssociationRoleId> roleId)
    {
        return CreateAssociation(origin.ToRtEntityId(), target.ToRtEntityId(), roleId);
    }

    private static RtAssociation CreateAssociation(RtEntityId origin, RtEntityId target,
        RtCkId<CkAssociationRoleId> roleId)
    {
        return new RtAssociation
        {
            AssociationId = OctoObjectId.GenerateNewId(),
            OriginRtId = origin.RtId,
            OriginCkTypeId = origin.CkTypeId,
            AssociationRoleId = roleId,
            TargetRtId = target.RtId,
            TargetCkTypeId = target.CkTypeId
        };
    }

    private static void SetupEntityRetrieval(IRepositoryDataSource dataSource, IList<RtEntity> entities)
    {
        var collection = A.Fake<IDataSourceCollection<OctoObjectId, RtEntity>>();
        A.CallTo(() => collection.DocumentsAsync(A<IOctoSession>._, A<IEnumerable<OctoObjectId>>._))
            .Returns(Task.FromResult<IReadOnlyList<RtEntity>>(entities.ToList()));
        A.CallTo(() => dataSource.GetRtCollection<RtEntity>(A<CkTypeGraph>._))
            .Returns(collection);
    }

    private static void SetupEntityRetrievalWithMissing(IRepositoryDataSource dataSource,
        IList<RtEntity> existingEntities)
    {
        var collection = A.Fake<IDataSourceCollection<OctoObjectId, RtEntity>>();
        A.CallTo(() => collection.DocumentsAsync(A<IOctoSession>._, A<IEnumerable<OctoObjectId>>._))
            .ReturnsLazily((IOctoSession _, IEnumerable<OctoObjectId> ids) =>
            {
                var requestedIds = ids.ToHashSet();
                var result = existingEntities.Where(e => requestedIds.Contains(e.RtId)).ToList();
                return Task.FromResult<IReadOnlyList<RtEntity>>(result);
            });
        A.CallTo(() => dataSource.GetRtCollection<RtEntity>(A<CkTypeGraph>._))
            .Returns(collection);
    }

    private static IReadOnlyList<RtAssociation> SetupStoredCopies(IRepositoryDataSource dataSource,
        RtEntity origin, RtEntity target, RtCkId<CkAssociationRoleId> roleId, int count)
    {
        var copies = Enumerable.Range(0, count).Select(_ => CreateAssociation(origin, target, roleId)).ToList();
        A.CallTo(() => dataSource.GetRtAssociationsAsync(A<IOctoSession>._, A<IEnumerable<RtOriginTargetPair>>._,
                A<RtAssociationBaseQueryOptions>._))
            .Returns(copies);
        A.CallTo(() => dataSource.GetRtAssociationsAsync(A<IOctoSession>._, A<IEnumerable<RtOriginTargetPair>>._,
                A<RtAssociationExtendedQueryOptions>._))
            .Returns(copies);
        return copies;
    }

    private static void SetupStoredEdgesOf(IRepositoryDataSource dataSource, RtEntity entity,
        RtCkId<CkAssociationRoleId> roleId, GraphDirections direction, IReadOnlyList<RtAssociation> edges)
    {
        var resultSet = A.Fake<IResultSet<RtAssociation>>();
        A.CallTo(() => resultSet.Items).Returns(edges);
        var multipleOrigin = A.Fake<IMultipleOriginResultSet<RtAssociation>>();
        IResultSet<RtAssociation>? outValue;
        A.CallTo(() => multipleOrigin.TryGetValue(entity.ToRtEntityId(), out outValue))
            .Returns(true).AssignsOutAndRefParameters(resultSet);
        A.CallTo(() => dataSource.GetRtAssociationsAsync(A<IOctoSession>._,
                A<IEnumerable<RtEntityId>>.That.Matches(ids => ids.Contains(entity.ToRtEntityId())),
                A<RtAssociationExtendedQueryOptions>.That.Matches(o =>
                    o.Direction == direction && roleId.Equals(o.RoleId))))
            .Returns(multipleOrigin);
    }

    private static void SetupEmptyAssociations(IRepositoryDataSource dataSource)
    {
        A.CallTo(() => dataSource.GetRtAssociationsAsync(A<IOctoSession>._, A<IEnumerable<RtOriginTargetPair>>._,
                A<RtAssociationExtendedQueryOptions>._))
            .Returns(new List<RtAssociation>());
    }

    private static void SetupExistingAssociation(IRepositoryDataSource dataSource,
        RtEntity origin, RtEntity target, RtCkId<CkAssociationRoleId> roleId)
    {
        var association = CreateAssociation(origin, target, roleId);
        A.CallTo(() => dataSource.GetRtAssociationOrDefaultAsync(A<IOctoSession>._,
                origin.ToRtEntityId(), target.ToRtEntityId(), roleId))
            .Returns(association);
        A.CallTo(() => dataSource.GetRtAssociationsAsync(A<IOctoSession>._,
                A<IEnumerable<RtOriginTargetPair>>._,
                A<RtAssociationBaseQueryOptions>._))
            .ReturnsLazily((IOctoSession _, IEnumerable<RtOriginTargetPair> pairs, RtAssociationBaseQueryOptions _) =>
            {
                var result = new List<RtAssociation>();
                foreach (var pair in pairs)
                {
                    if (pair.Origin.Equals(origin.ToRtEntityId()) &&
                        pair.Target.Equals(target.ToRtEntityId()) &&
                        pair.AssociationRoleId.Equals(roleId))
                    {
                        result.Add(association);
                    }
                }
                return Task.FromResult<IReadOnlyList<RtAssociation>>(result);
            });
    }

    private static void SetupExistingAssociationInGetRtAssociationsAsync(IRepositoryDataSource dataSource,
        RtEntity origin, RtEntity target, RtCkId<CkAssociationRoleId> roleId)
    {
        var association = CreateAssociation(origin, target, roleId);
        A.CallTo(() => dataSource.GetRtAssociationsAsync(A<IOctoSession>._, A<IEnumerable<RtOriginTargetPair>>._,
                A<RtAssociationExtendedQueryOptions>._))
            .Returns([association]);
    }

    private static void SetupMultiplicity(IRepositoryDataSource dataSource, RtEntity entity,
        RtCkId<CkAssociationRoleId> roleId, GraphDirections direction, CurrentMultiplicity multiplicity)
    {
        var pair = new RtEntityRoleIdDirectionPair(entity.ToRtEntityId(), roleId, direction);
        var result = new RtAssociationsMultiplicityResult(pair, multiplicity);

        A.CallTo(() => dataSource.GetRtAssociationsMultiplicityAsync(A<IOctoSession>._,
                A<IEnumerable<RtEntityRoleIdDirectionPair>>.That.Matches(x =>
                    x.Any(p => p.RtEntityId.Equals(entity.ToRtEntityId()) &&
                               p.CkRoleId.Equals(roleId) &&
                               p.Direction == direction))))
            .Returns([result]);
    }

    #endregion

    #region Legacy Tests (optimiert)

    [Fact]
    public async Task ValidateAsync_Composition_OK()
    {
        var ckCacheService = await fixture.GetCacheServiceAsync();
        var target = CreateEntity(TestCkIds.RtCkContinentTypeId);
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);

        var session = A.Fake<IOctoSession>();
        var repositoryDataSource = A.Fake<IRepositoryDataSource>();
        A.CallTo(() => repositoryDataSource.TenantId).Returns(fixture.TenantId);
        SetupEmptyAssociations(repositoryDataSource);
        SetupEntityRetrieval(repositoryDataSource, [target, origin]);

        var operationResult = new OperationResult();
        var originFileResolver = new OriginFileResolver("Test");
        var graphRuleEngine = new GraphRuleEngine(ckCacheService);

        var ruleEngineResult = await graphRuleEngine.ValidateAsync(session, repositoryDataSource,
            [EntityUpdateInfo<RtEntity>.CreateInsert(origin)],
            [
                AssociationUpdateInfo.CreateInsert(origin.ToRtEntityId(), target.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId)
            ],
            originFileResolver, operationResult);

        Assert.Single(ruleEngineResult.RtAssociationsToCreate);
        Assert.Empty(ruleEngineResult.RtAssociationsToDelete);
        Assert.Empty(operationResult.Messages);
        Assert.False(operationResult.HasErrors);
        Assert.False(operationResult.HasFatalErrors);
    }

    [Fact]
    public async Task ValidateAsync_Composition_Missing_Fail()
    {
        var ckCacheService = await fixture.GetCacheServiceAsync();
        var origin = CreateEntity(TestCkIds.RtCkCountryTypeId);

        var session = A.Fake<IOctoSession>();
        var repositoryDataSource = A.Fake<IRepositoryDataSource>();
        A.CallTo(() => repositoryDataSource.TenantId).Returns(fixture.TenantId);

        var operationResult = new OperationResult();
        var originFileResolver = new OriginFileResolver("Test");
        var graphRuleEngine = new GraphRuleEngine(ckCacheService);

        var ruleEngineResult = await graphRuleEngine.ValidateAsync(session, repositoryDataSource,
            [EntityUpdateInfo<RtEntity>.CreateInsert(origin)],
            originFileResolver, operationResult);

        Assert.Empty(ruleEngineResult.RtAssociationsToCreate);
        Assert.Empty(ruleEngineResult.RtAssociationsToDelete);
        Assert.Single(operationResult.Messages);
        Assert.False(operationResult.HasErrors);
        Assert.True(operationResult.HasFatalErrors);
        Assert.Equal(6, operationResult.Messages[0].MessageNumber);
    }

    #endregion
}