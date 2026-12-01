using FakeItEasy;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.Repositories;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Repositories;

/// <summary>
///     The released-document lock on the paths that bypass the write funnel (design note D10): the bulk import of
///     entities (RT import, blueprint seed, re-apply), the import of associations and the delete of associations by id.
///     An import that changes a released document is refused; one that carries its stored content is a no-op (the entity
///     is not written); a document that does not exist yet is imported as it is, with the number from the file.
/// </summary>
public class ReleasedDocumentImportLockTests
{
    private readonly ReleasedDocumentTestModel _model = new();
    private readonly IOctoSession _session = A.Fake<IOctoSession>();

    public ReleasedDocumentImportLockTests()
    {
        _model.StoreRange(changeable: ["PaymentStatus"]);
    }

    private Task<IReadOnlyList<RtEntity>> FilterAsync(params RtEntity[] entities) =>
        ReleasedDocumentLock.FilterImportAsync(_session, _model.DataSource, _model.Cache, entities);

    private RtEntity CopyOf(RtEntity stored)
    {
        var copy = new RtEntity(stored.GetRtCkTypeId(), stored.RtId);
        foreach (var (name, value) in stored.Attributes)
        {
            copy.SetAttributeRawValue(name, value is List<string> list ? list.ToList() : value);
        }

        return copy;
    }

    // Abuse case 9
    [Fact]
    public async Task ImportThatChangesAReleasedDocument_IsRefused()
    {
        var released = _model.StoreInvoice(ReleasedDocumentTestModel.Released);
        var changed = CopyOf(released);
        changed.SetAttributeRawValue("Amount", 1.0);

        var refused = await Assert.ThrowsAsync<ReleasedDocumentLockedException>(() => FilterAsync(changed));

        var refusal = Assert.Single(refused.Refusals);
        Assert.Equal(ReleasedDocumentLock.OperationImport, refusal.Operation);
        Assert.Equal(["Amount"], refusal.Changes);
        Assert.Equal(168, Assert.Single(refused.OperationResult.Messages).MessageNumber);
    }

    [Fact]
    public async Task ImportWithoutTheNumber_IsRefused_BecauseItWouldClearIt()
    {
        var released = _model.StoreInvoice(ReleasedDocumentTestModel.Released);
        var withoutNumber = CopyOf(released);
        withoutNumber.SetAttributeRawValue("Number", null);

        var refused = await Assert.ThrowsAsync<ReleasedDocumentLockedException>(() => FilterAsync(withoutNumber));

        Assert.Equal(["Number"], Assert.Single(refused.Refusals).Changes);
    }

    // Abuse case 10, 11 (identical re-apply)
    [Fact]
    public async Task ImportOfTheStoredContent_IsANoOp_AndTheOthersAreWritten()
    {
        var released = _model.StoreInvoice(ReleasedDocumentTestModel.Released);
        var draft = _model.StoreInvoice(ReleasedDocumentTestModel.Draft);
        var draftEdit = CopyOf(draft);
        draftEdit.SetAttributeRawValue("Title", "edited");
        var newReleased = _model.NewInvoice(ReleasedDocumentTestModel.Released);
        newReleased.SetAttributeRawValue("Number", "RE-2025-00042");

        var written = await FilterAsync(CopyOf(released), draftEdit, newReleased);

        Assert.Equal([draftEdit.RtId, newReleased.RtId], written.Select(e => e.RtId));
        Assert.Equal("RE-2025-00042", written[1].GetAttributeValueOrDefault("Number"));
    }

    [Fact]
    public async Task ReApplyThatOnlyStampsTheBlueprintAnew_IsANoOp()
    {
        var released = _model.StoreInvoice(ReleasedDocumentTestModel.Released);
        released.SetAttributeRawValue("RtBlueprintAppliedAt", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var reApplied = CopyOf(released);
        reApplied.SetAttributeRawValue("RtBlueprintAppliedAt", DateTime.UtcNow);
        reApplied.SetAttributeRawValue("RtBlueprintSource", "Doc-1.0.1");

        Assert.Empty(await FilterAsync(reApplied));
    }

    [Fact]
    public async Task ImportThatChangesOnlyAChangeableAttribute_IsWritten()
    {
        var released = _model.StoreInvoice(ReleasedDocumentTestModel.Released);
        var paid = CopyOf(released);
        paid.SetAttributeRawValue("PaymentStatus", "Paid");

        var written = await FilterAsync(paid);

        Assert.Same(paid, Assert.Single(written));
    }

    [Fact]
    public async Task ImportBatch_WithOneRefusedDocument_IsRefusedAsAWhole()
    {
        var released = _model.StoreInvoice(ReleasedDocumentTestModel.Released);
        var changed = CopyOf(released);
        changed.SetAttributeRawValue("Title", "changed");

        await Assert.ThrowsAsync<ReleasedDocumentLockedException>(() =>
            FilterAsync(_model.NewInvoice(ReleasedDocumentTestModel.Draft), changed));
    }

    [Fact]
    public async Task AssociationImport_DropsTheStoredOnes_AndRefusesANewOne()
    {
        var released = _model.StoreInvoice(ReleasedDocumentTestModel.Released);
        var customer = _model.StoreNote("customer");
        var other = _model.StoreNote("other");
        var stored = _model.Association(released, customer);
        _model.StoredAssociations.Add(stored);
        var inbound = _model.Association(other, released);

        var written = await ReleasedDocumentLock.FilterAssociationImportAsync(_session, _model.DataSource,
            _model.Cache, [_model.Association(released, customer), inbound]);
        Assert.Same(inbound, Assert.Single(written));

        var refused = await Assert.ThrowsAsync<ReleasedDocumentLockedException>(() =>
            ReleasedDocumentLock.FilterAssociationImportAsync(_session, _model.DataSource, _model.Cache,
                [_model.Association(released, other)]));
        Assert.Equal(ReleasedDocumentLock.OperationAssociation, Assert.Single(refused.Refusals).Operation);
    }

    // An archive import: the new released document is written first, then its outbound associations.
    [Fact]
    public async Task AssociationImport_WritesTheAssociationsOfADocumentTheSameImportWroteAsNew()
    {
        var customer = _model.StoreNote("customer");
        var imported = _model.NewInvoice(ReleasedDocumentTestModel.Released);
        imported.SetAttributeRawValue("Number", "RE-2025-00042");
        var draft = _model.StoreInvoice(ReleasedDocumentTestModel.Draft);
        var releasing = CopyOf(draft);
        releasing.SetAttributeRawValue("DocumentState", ReleasedDocumentTestModel.Released);
        var releasedBefore = _model.StoreInvoice(ReleasedDocumentTestModel.Released);

        var writtenEntities = await FilterAsync(imported, releasing, CopyOf(releasedBefore));
        Assert.Equal([imported.RtId, releasing.RtId], writtenEntities.Select(e => e.RtId));
        _model.Store(imported);
        draft.SetAttributeRawValue("DocumentState", ReleasedDocumentTestModel.Released);

        var associations = new[] { _model.Association(imported, customer), _model.Association(draft, customer) };
        var written = await ReleasedDocumentLock.FilterAssociationImportAsync(_session, _model.DataSource,
            _model.Cache, associations);
        Assert.Equal(associations, written);

        // A document released before the import keeps its outbound associations locked.
        var refused = await Assert.ThrowsAsync<ReleasedDocumentLockedException>(() =>
            ReleasedDocumentLock.FilterAssociationImportAsync(_session, _model.DataSource, _model.Cache,
                [_model.Association(releasedBefore, customer)]));
        Assert.Equal(releasedBefore.RtId, Assert.Single(refused.Refusals).DocumentId.RtId);

        // Another session did not write the new document: for it the document is released and locked.
        await Assert.ThrowsAsync<ReleasedDocumentLockedException>(() =>
            ReleasedDocumentLock.FilterAssociationImportAsync(A.Fake<IOctoSession>(), _model.DataSource,
                _model.Cache, [_model.Association(imported, customer)]));
    }

    // A decoy: an entity of another numbered collection with the id of a stored released document is written (its own
    // collection holds nothing of that id), but it does not unlock the released document's outbound associations.
    [Fact]
    public async Task AssociationImport_StaysLocked_WhenTheImportWroteAnEntityOfAnotherCollectionWithTheSameId()
    {
        var released = _model.StoreInvoice(ReleasedDocumentTestModel.Released);
        var customer = _model.StoreNote("customer");
        var decoy = new RtEntity(_model.CreditNoteId, released.RtId);
        decoy.SetAttributeRawValue("DocumentState", ReleasedDocumentTestModel.Draft);

        Assert.Equal([decoy], await FilterAsync(decoy));
        _model.Store(decoy);

        var refused = await Assert.ThrowsAsync<ReleasedDocumentLockedException>(() =>
            ReleasedDocumentLock.FilterAssociationImportAsync(_session, _model.DataSource, _model.Cache,
                [_model.Association(released, customer)]));
        Assert.Equal(released.RtId, Assert.Single(refused.Refusals).DocumentId.RtId);
    }

    // A stored decoy of another numbered collection with the id of a released document, listed first, does not hide
    // the released document: the lock tells the two documents of one id apart by their collection.
    [Fact]
    public async Task AssociationImport_WithAStoredDecoyOfTheSameIdListedFirst_StaysLocked()
    {
        var released = _model.StoreInvoice(ReleasedDocumentTestModel.Released);
        var customer = _model.StoreNote("customer");
        var other = _model.StoreNote("other customer");
        var decoy = StoreDecoy(released);

        var refused = await Assert.ThrowsAsync<ReleasedDocumentLockedException>(() =>
            ReleasedDocumentLock.FilterAssociationImportAsync(_session, _model.DataSource, _model.Cache,
                [_model.Association(decoy, customer), _model.Association(released, other)]));

        var refusal = Assert.Single(refused.Refusals);
        Assert.Equal(_model.InvoiceId.FullName, refusal.DocumentId.CkTypeId.FullName);
        Assert.Equal(released.RtId, refusal.DocumentId.RtId);
    }

    [Fact]
    public async Task EntityImport_WithAStoredDecoyOfTheSameIdListedFirst_StaysLocked()
    {
        var released = _model.StoreInvoice(ReleasedDocumentTestModel.Released);
        var decoy = StoreDecoy(released);
        var decoyEdit = CopyOf(decoy);
        decoyEdit.SetAttributeRawValue("Title", "decoy edit");
        var changed = CopyOf(released);
        changed.SetAttributeRawValue("Amount", 1.0);

        var refused = await Assert.ThrowsAsync<ReleasedDocumentLockedException>(() => FilterAsync(decoyEdit, changed));

        var refusal = Assert.Single(refused.Refusals);
        Assert.Equal(_model.InvoiceId.FullName, refusal.DocumentId.CkTypeId.FullName);
        Assert.Equal(["Amount"], refusal.Changes);
    }

    private RtEntity StoreDecoy(RtEntity released)
    {
        var decoy = new RtEntity(_model.CreditNoteId, released.RtId);
        decoy.SetAttributeRawValue("Title", "decoy");
        decoy.SetAttributeRawValue("DocumentState", ReleasedDocumentTestModel.Draft);
        _model.Store(decoy);
        return decoy;
    }

    [Fact]
    public async Task DeleteOfAnOutboundAssociationById_IsRefused_AnInboundOneIsNot()
    {
        var released = _model.StoreInvoice(ReleasedDocumentTestModel.Released);
        var customer = _model.StoreNote("customer");
        var outbound = _model.Association(released, customer);
        var inbound = _model.Association(customer, released);
        _model.StoredAssociations.AddRange([outbound, inbound]);

        await ReleasedDocumentLock.CheckAssociationDeleteAsync(_session, _model.DataSource, _model.Cache,
            [inbound.AssociationId]);
        await Assert.ThrowsAsync<ReleasedDocumentLockedException>(() =>
            ReleasedDocumentLock.CheckAssociationDeleteAsync(_session, _model.DataSource, _model.Cache,
                [inbound.AssociationId, outbound.AssociationId]));
    }
}
